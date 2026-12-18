using System.Net;
using System.IO;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Nox.Domain;
using Nox.Infrastructure;
using Nox.Desktop;
using Nox.Desktop.Presentation;
using Nox.Desktop.Themes;
using Nox.Desktop.Controls;
using ThemeMode = Nox.Domain.ThemeMode;

namespace Nox.Tests;

internal static class Program
{
    private const string Link = "vless://11111111-1111-4111-8111-111111111111@example.org:443?security=tls&sni=example.org#Test";
    private static int passed;
    [STAThread]
    private static int Main()
    {
        try
        {
            if (Environment.GetCommandLineArgs().Contains("--proxy-tests"))
            {
                TestSystemProxy();
                Console.WriteLine($"PASS: {passed} proxy checks; Windows settings were not changed.");
                return 0;
            }
            if (Environment.GetCommandLineArgs().Contains("--signal-target")) return SignalTarget();
            if (Environment.GetCommandLineArgs().Contains("--signal-probe")) return SignalProbe();
            RunAsync().GetAwaiter().GetResult();
            TestCoreDiagnostics();
            TestProcessShutdown();
            if (Environment.GetCommandLineArgs().Contains("--native-check")) ValidateNative();
            if (!Environment.GetCommandLineArgs().Contains("--no-ui")) RenderAndTestPresentation();
            Console.WriteLine($"PASS: {passed} checks. No VPN connection, elevation, routes or driver installation performed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAILED: " + name);
        passed++; Console.WriteLine("OK " + name);
    }
    private static void TestSystemProxy()
    {
        var original = new ProxySettings(13, "corporate:8080", "<local>", "https://pac.example.org/config");
        var access = new FakeProxySettings(original);
        var journal = new FakeProxyJournal();
        var proxy = new WindowsSystemProxy(access, journal, (_, _) => false);
        proxy.Enable(18541);
        Check(access.Current.Flags == 3 && access.Current.Server!.Contains("127.0.0.1:18541") &&
            journal.Record?.Before == original, "backup precedes local proxy enable; PAC/autodetect disabled");
        proxy.Restore();
        Check(access.Current == original && journal.Record is null, "original proxy and PAC restored");
        proxy.Enable(18542);
        var userChanged = original with { Server = "another-app:9000" };
        access.Current = userChanged;
        proxy.Restore();
        Check(access.Current == userChanged, "external proxy changes preserved");
        proxy.Enable(18543);
        new WindowsSystemProxy(access, journal, (_, _) => false).RecoverIfOrphaned();
        Check(access.Current == userChanged && journal.Record is null, "orphaned proxy lease recovered");
        var broken = new FakeProxyJournal { FailSave = true };
        var untouched = new FakeProxySettings(original);
        try { new WindowsSystemProxy(untouched, broken, (_, _) => false).Enable(18544); }
        catch (IOException) { }
        Check(untouched.Writes == 0, "backup failure cannot modify Windows proxy");
        var link = ProxyLink.Parse(Link);
        using var xray = JsonDocument.Parse(CoreConfiguration.XrayHttp(link, "93.184.216.34", 18545));
        Check(xray.RootElement.GetProperty("inbounds")[0].GetProperty("protocol").GetString() == "http" &&
            xray.RootElement.GetProperty("inbounds")[0].GetProperty("listen").GetString() == "127.0.0.1", "Xray HTTP binds loopback");
        using var sing = JsonDocument.Parse(CoreConfiguration.SystemProxy(CoreConfiguration.Tun(link, "93.184.216.34", new()), 18546));
        var inbound = sing.RootElement.GetProperty("inbounds");
        Check(inbound.GetArrayLength() == 1 && inbound[0].GetProperty("type").GetString() == "mixed" &&
            !inbound[0].TryGetProperty("auto_route", out _), "proxy configuration has no TUN/routes");
    }
    private static void TestCoreDiagnostics()
    {
        var log = new CoreProcessLog(["synthetic-secret", "server.example.org"]);
        void Write(string text, int channel = 0)
        {
            var chars = text.ToCharArray();
            log.Append(chars, chars.Length, channel);
        }
        Write("\u001b[31mFATAL\u001b[0m start inbound/tun: permission denied for synthetic-");
        Write("INFO stdout is unrelated\n", 1);
        Write("secret at server.example.org\n");
        Check(log.Summary.Contains("permission denied") && !log.Summary.Contains("synthetic-secret") &&
            !log.Summary.Contains("server.example.org") && !log.Summary.Contains('\u001b'),
            "core failure retains cause but strips credentials, endpoint and ANSI");
        Write("ERROR password=not-predeclared token=opaque-value vless://someone@host:443\n");
        Check(!log.Summary.Contains("not-predeclared") && !log.Summary.Contains("opaque-value") &&
            !log.Summary.Contains("someone@host"), "unknown key/value and link credentials redacted");
        Write(new string('x', 5000) + "ERROR secret-fragment\n");
        Check(!log.Summary.Contains("secret-fragment"), "overlong core log line dropped rather than partially exposed");
        Write("FATAL configure tun: adapter failed");
        log.Complete();
        Check(log.Summary.Contains("adapter failed"), "final unterminated core error retained");
        Check(WindowsTunnelEngine.FindCompetingTun([("tun0", "sing-tun Tunnel", true)]) == "tun0",
            "active competing Hiddify TUN detected before changing routes");
        Check(WindowsTunnelEngine.FindCompetingTun([("tun0", "sing-tun Tunnel", false),
            ("NOX-TUN", "sing-tun Tunnel", true), ("Ethernet", "Intel Ethernet", true)]) is null,
            "inactive TUN, own TUN and physical adapters not mistaken for competing VPN");
    }
    private static Process StartSelf(string argument, bool noWindow)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Nox.Tests.exe"))
        {
            UseShellExecute = false, CreateNoWindow = noWindow, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add(argument);
        return Process.Start(info)!;
    }
    private static int SignalTarget()
    {
        using var stopped = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stopped.Set(); };
        Console.WriteLine("READY"); Console.Out.Flush();
        if (!stopped.Wait(TimeSpan.FromSeconds(15))) return 2;
        Console.WriteLine("STOPPED");
        return 0;
    }
    private static int SignalProbe()
    {
        // Console apphosts may attach to their parent despite CREATE_NO_WINDOW.
        // Detach only this disposable worker, never the main test runner's terminal.
        _ = Console.Out; _ = Console.Error;
        FreeProbeConsole();
        // This worker runs with CREATE_NO_WINDOW, just like the WPF coordinator.
        // Its disposable child has a private hidden console, but no network/TUN at all.
        for (var i = 0; i < 2; i++)
        {
            using var child = StartSelf("--signal-target", noWindow: false);
            try
            {
                if (child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() != "READY")
                    throw new Exception("Signal target not ready");
                if (!WindowsCoreSignal.TryInterrupt(child, out var reason)) throw new Exception("Private console signal was refused: " + reason);
                if (!child.WaitForExit(5000) || child.ExitCode != 0 ||
                    !child.StandardOutput.ReadToEnd().Contains("STOPPED")) throw new Exception("Graceful signal was not received");
            }
            finally { if (!child.HasExited) { child.Kill(true); child.WaitForExit(5000); } }
        }
        return 0;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "FreeConsole")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool FreeProbeConsole();
    private static void TestProcessShutdown()
    {
        using (var probe = StartSelf("--signal-probe", noWindow: true))
        {
            var output = probe.StandardOutput.ReadToEndAsync();
            var error = probe.StandardError.ReadToEndAsync();
            try
            {
                if (!probe.WaitForExit(20000)) throw new Exception("Signal probe timed out");
                if (probe.ExitCode != 0) throw new Exception($"Signal probe failed ({probe.ExitCode}): " + error.Result + output.Result);
                Check(true, "graceful CTRL_BREAK reaches only the private child console, twice");
            }
            finally { if (!probe.HasExited) probe.Kill(true); }
        }
        using var child = StartSelf("--signal-target", noWindow: true);
        try
        {
            Check(child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() == "READY",
                "owned process shutdown fixture ready without VPN");
            using (var job = new WindowsJob()) { job.Add(child); }
            Check(child.WaitForExit(5000), "Job close confirms owned process termination");
        }
        finally { if (!child.HasExited) { child.Kill(true); child.WaitForExit(5000); } }
    }
    private static void Reject(Action action, string name)
    {
        try { action(); } catch (NoxException) { Check(true, name); return; }
        throw new Exception("FAILED (accepted): " + name);
    }
    private static ServerProfile Profile(string id = "one") => new(id, "Германия", "DE", "Frankfurt", Link);
    private static SavedState Fixture() => new(new("https://api.example.org", "nox_demo", "Личный профиль",
        "test-session-token-never-real", 1_900_000_000, [Profile(), new("two", "Нидерланды", "NL", "Amsterdam", Link)]),
        [], "one", new());
    private static async Task RunAsync()
    {
        await TestUpdatesAndSplitAsync();
        var link = ProxyLink.Parse(Link);
        Check(link.Protocol == "vless" && link.Host == "example.org" && link.Name == "Test", "parse VLESS");
        Check(!link.ToString().Contains(link.Credential), "safe link formatting");
        Check(!Profile().ToString().Contains("11111111"), "safe profile formatting");
        Reject(() => ProxyLink.Parse("vless://bad@example.org:443"), "invalid UUID rejected");
        Reject(() => ProxyLink.Parse(Link.Replace("#Test", "&security=none")), "duplicate security rejected");
        Reject(() => ProxyLink.Parse(Link.Replace("#Test", "&allowInsecure=1")), "insecure TLS rejected");
        Reject(() => ProxyLink.Parse("{\"outbounds\":[]}"), "arbitrary privileged JSON rejected");
        Reject(() => ProxyLink.Parse("https://example.org/sub"), "subscriptions not interpreted as VPN links");
        var ss = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-128-gcm:password@example.org:443"));
        Check(ProxyLink.Parse("ss://" + ss + "#Legacy").Name == "Legacy", "legacy Shadowsocks");
        var sip = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-128-gcm:password"));
        Check(ProxyLink.Parse("ss://" + sip + "@example.org:443").Method == "aes-128-gcm", "SIP002 Shadowsocks");
        Check(ProxyLink.Parse(Link.Replace("&sni", "&amp;sni")).ServerName == "example.org", "HTML-escaped 3x-ui link");
        Check(ProxyLink.Parse(Link.Replace("#Test", "&pbk=ab+cd#Test")).Option("pbk") == "ab+cd", "plus preserved in share-link keys");
        var extraLink = Link.Replace("security=tls", "type=xhttp&extra=" + Uri.EscapeDataString("{\"noGRPCHeader\":true}") + "&security=tls");
        Check(!ProxyLink.Parse(extraLink).SupportsFallback, "XHTTP does not silently fall back to plain TCP");
        Reject(() => ProxyLink.Parse(Link.Replace("#Test", "&extra=%5B%5D")), "non-XHTTP extra rejected");
        Check(CorePlan.For(link, new()).SequenceEqual(new[] { "Hiddify", "Xray", "sing-box" }), "automatic engine plan");
        Check(CorePlan.For(link, new(AutomaticFallback: false, Core: CorePreference.Hiddify)).SequenceEqual(new[] { "Hiddify" }), "explicit Hiddify without fallback");
        Reject(() => CorePlan.For(ProxyLink.Parse(extraLink), new(Core: CorePreference.SingBox)), "unsupported explicit sing-box rejected");
        var encryptedLink = ProxyLink.Parse(Link.Replace("#Test", "&encryption=mlkem768x25519plus.native.0rtt.synthetic"));
        Check(!encryptedLink.SupportsFallback && CorePlan.For(encryptedLink, new()).Count == 2, "VLESS Encryption never downgraded by fallback");
        Check(JsonSerializer.Deserialize<UserSettings>("{\"Theme\":2,\"AutomaticFallback\":true,\"Mtu\":1500,\"Dns\":\"1.1.1.1\"}")?.Core == CorePreference.Auto,
            "0.1 settings migrate to automatic engine choice");
        var lostEncryption = "{\"outbounds\":[{\"type\":\"vless\",\"server\":\"example.org\",\"server_port\":443,\"uuid\":\"11111111-1111-4111-8111-111111111111\"}]}";
        Reject(() => CoreConfiguration.HiddifyTun(lostEncryption, encryptedLink, "93.184.216.34", new()), "Hiddify encryption loss fails closed");
        var xray = CoreConfiguration.Xray(link, "93.184.216.34", 10888, "test-user", "test-password");
        using (var json = JsonDocument.Parse(xray))
        {
            Check(json.RootElement.GetProperty("inbounds")[0].GetProperty("listen").GetString() == "127.0.0.1", "SOCKS binds loopback only");
            Check(json.RootElement.GetProperty("inbounds")[0].GetProperty("settings").GetProperty("auth").GetString() == "password", "SOCKS authenticated");
        }
        var tun = CoreConfiguration.Tun(link, "93.184.216.34", new(), 10888, "test-user", "test-password");
        using (var json = JsonDocument.Parse(tun))
        {
            var inbound = json.RootElement.GetProperty("inbounds")[0];
            Check(inbound.GetProperty("address").GetArrayLength() == 2, "IPv4 and IPv6 captured");
            Check(inbound.GetProperty("strict_route").GetBoolean(), "strict DNS routing");
            Check(inbound.GetProperty("route_exclude_address")[0].GetString() == "93.184.216.34/32", "transport bypass prevents loops");
            Check(json.RootElement.GetProperty("route").GetProperty("final").GetString() == "proxy", "TUN final outbound is proxy");
        }
        Check(CoreConfiguration.Tun(link, "93.184.216.34", new()).Contains("\"uuid\""), "native sing-box fallback generated");
        await TestApiAsync();
        await TestStoreAsync();
        await TestBackgroundSchedulingAsync();
    }
    private static async Task TestBackgroundSchedulingAsync()
    {
        var access = new FakeProxySettings(new ProxySettings(1, null, null, null));
        var proxy = new WindowsSystemProxy(access, new FakeProxyJournal(), (_, _) => false);
        await using var engine = new WindowsTunnelEngine(ConnectionMode.SystemProxy, proxy);
        using var cancel = new CancellationTokenSource();
        var uiContext = new SynchronizationContext();
        var preparingOnCaller = false;
        var cleanupOffUi = false;
        var attempts = 0;
        engine.StateChanged += state =>
        {
            if (state.Phase == TunnelPhase.Preparing)
            {
                preparingOnCaller = ReferenceEquals(SynchronizationContext.Current, uiContext);
                cancel.Cancel(); // No binary validation, DNS, subprocess or VPN is allowed in this test.
            }
            if (state.Phase == TunnelPhase.Connecting) attempts++;
            if (state.Phase == TunnelPhase.Idle) cleanupOffUi = SynchronizationContext.Current is null;
        };
        var previous = SynchronizationContext.Current;
        Task work;
        try
        {
            SynchronizationContext.SetSynchronizationContext(uiContext);
            work = engine.ConnectAsync(Profile(), new(), cancel.Token);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        await work;
        Check(preparingOnCaller && cleanupOffUi && attempts == 0 && access.Writes == 0,
            "startup publishes cancellable state immediately and cleans up away from UI context");
    }
    private static async Task TestUpdatesAndSplitAsync()
    {
        Check(ReleaseUpdater.IsNewer("windows-v0.10.0", new Version(0, 9, 0), out _) &&
            !ReleaseUpdater.IsNewer("v0.3.0-beta", new Version(0, 2, 0), out _) &&
            !ReleaseUpdater.IsNewer("v0.3.0", new Version(0, 3, 0, 0), out _),
            "Windows update versions are stable and compared numerically");
        var old = JsonSerializer.Deserialize<UserSettings>("{\"Mtu\":1500}")!;
        Check(old.AutomaticUpdates && old.ExcludedApps is null &&
            old.UpdateRepository == UserSettings.DefaultUpdateRepository,
            "old settings get the Windows update repository");
        var legacyStore = new MemoryStore(Fixture() with
        {
            Settings = new UserSettings(UpdateRepository: UserSettings.LegacyAndroidRepository)
        });
        var legacyModel = new MainViewModel(new FakeDirectory(), legacyStore, new FakeEngine(), new FakePlatform());
        await legacyModel.InitializeAsync();
        Check(legacyModel.UpdateRepository == UserSettings.DefaultUpdateRepository &&
            legacyStore.State.Settings.UpdateRepository == UserSettings.DefaultUpdateRepository,
            "saved Android repository is migrated and persisted");
        await legacyModel.DisposeAsync();
        var paths = SplitTunnel.Normalize([@"C:\Apps\Browser.exe", @"c:\apps\browser.EXE", ""]);
        Check(paths.Length == 1, "split paths deduplicated case-insensitively");
        foreach (var invalid in new[] { "browser.exe", @"\\host\app.exe", @"C:\Apps\a.exe:stream.exe", @"C:\Apps\*.exe" })
            Reject(() => SplitTunnel.Normalize([invalid]), "invalid split path rejected: " + invalid);
        var settings = new UserSettings(ExcludedApps: paths);
        var link = ProxyLink.Parse(Link);
        var parsed = "{\"outbounds\":[{\"type\":\"vless\",\"server\":\"example.org\",\"server_port\":443,\"uuid\":\"11111111-1111-4111-8111-111111111111\"}]}";
        foreach (var config in new[] { CoreConfiguration.Tun(link, "93.184.216.34", settings, 10888),
            CoreConfiguration.Tun(link, "93.184.216.34", settings),
            CoreConfiguration.HiddifyTun(parsed, link, "93.184.216.34", settings) })
        {
            using var json = JsonDocument.Parse(config);
            var route = json.RootElement.GetProperty("route");
            Check(route.GetProperty("find_process").GetBoolean() &&
                route.GetProperty("rules")[0].GetProperty("process_path")[0].GetString() == paths[0] &&
                route.GetProperty("rules")[0].GetProperty("outbound").GetString() == "direct" &&
                route.GetProperty("final").GetString() == "proxy", "all TUN cores preserve full-path direct exclusions");
        }
        var fixture = JsonSerializer.Serialize(new object[] {
            new { draft = false, prerelease = false, tag_name = "windows-v0.4.0", assets = new[] {
                new { name = ReleaseUpdater.AssetName, digest = "sha256:" + new string('a', 64), size = 123,
                    browser_download_url = "https://github.com/test/nox/releases/download/windows-v0.4.0/nox-windows-x64.zip" } } },
            new { draft = false, prerelease = false, tag_name = "v99.0.0", assets = Array.Empty<object>() }
        });
        using var updater = new ReleaseUpdater(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(fixture) })));
        var release = await updater.CheckAsync("test/nox", new Version(0, 3, 0), default);
        Check(release?.Version == new Version(0, 4, 0) && release.Size == 123, "Android-only releases do not mask Windows update");
        var root = Path.Combine(FindRoot(), "artifacts", "update-path-tests");
        foreach (var name in new[] { "../escape.exe", @"..\escape.exe", "/root.exe", "C:/bad.exe", "file.exe:ads", "NUL.exe" })
            Reject(() => ReleaseUpdater.EntryPath(root, name), "ZIP unsafe path rejected: " + name);
        Check(ReleaseUpdater.EntryPath(root, "native/xray.exe") == Path.Combine(root, "native", "xray.exe"), "ZIP native file stays in root");
        var fixtureDirectory = Path.Combine(FindRoot(), "artifacts", "zip-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureDirectory);
        try
        {
            var archivePath = Path.Combine(fixtureDirectory, "safe.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(archivePath, System.IO.Compression.ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(zip.CreateEntry("native/test.txt").Open());
                writer.Write("fixture");
            }
            ReleaseUpdater.ExtractArchive(archivePath, Path.Combine(fixtureDirectory, "safe"), default);
            Check(File.ReadAllText(Path.Combine(fixtureDirectory, "safe/native/test.txt")) == "fixture", "ZIP extraction preserves nested files");
            var badArchive = Path.Combine(fixtureDirectory, "bad.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(badArchive, System.IO.Compression.ZipArchiveMode.Create))
                zip.CreateEntry("../escape.txt");
            Reject(() => ReleaseUpdater.ExtractArchive(badArchive, Path.Combine(fixtureDirectory, "bad"), default),
                "ZIP traversal is blocked during extraction");
            Check(!File.Exists(Path.Combine(fixtureDirectory, "escape.txt")), "ZIP cannot write outside staging");
        }
        finally { Directory.Delete(fixtureDirectory, true); }
    }
    private static async Task TestApiAsync()
    {
        var response = JsonSerializer.Serialize(new
        {
            session_token = "test-session-token-never-real", expires_at = 1_900_000_000,
            profile = new { nickname = "alice", display_name = "Alice" },
            servers = new[] { new { id = "one", name = "Germany", country_code = "DE", location = "Frankfurt", config = Link } }
        });
        var requests = 0;
        var handler = new Handler(async request =>
        {
            requests++;
            Check(request.RequestUri!.Scheme == "https", "API HTTPS");
            if (request.RequestUri.AbsolutePath.EndsWith("open"))
                Check((await request.Content!.ReadAsStringAsync()).Contains("\"alice\""), "nickname normalized");
            else Check(request.Headers.Authorization?.Parameter == "test-session-token-never-real", "opaque token for refresh");
            return new(HttpStatusCode.OK) { Content = new StringContent(response) };
        });
        using var api = new DirectoryClient(handler);
        var session = await api.OpenAsync("https://api.example.org", " Alice ", default);
        Check(session.Servers.Count == 1 && session.Servers[0].CountryCode == "DE", "existing API response contract");
        await api.RefreshAsync(session, default);
        Reject(() => DirectoryClient.Endpoint("http://api.example.org"), "HTTP endpoint rejected");
        Reject(() => DirectoryClient.Endpoint("https://secret@api.example.org"), "credentials in endpoint rejected");
        Check(requests == 2, "no unexpected API calls");
        using var redirect = new DirectoryClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect))));
        try { await redirect.OpenAsync("https://api.example.org", "alice", default); throw new Exception("redirect accepted"); }
        catch (NoxException) { Check(true, "redirect rejected"); }
        using var expired = new DirectoryClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))));
        try { await expired.RefreshAsync(session, default); throw new Exception("401 accepted"); }
        catch (NoxException error) { Check(error.Code == "SESSION_EXPIRED", "401 exposes safe expiry code"); }
    }
    private static async Task TestStoreAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "opencode", "nox-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "state.dpapi");
        try
        {
            var store = new ProtectedStateStore(path);
            Check((await store.LoadAsync(default)).Session is null, "empty store");
            await store.SaveAsync(Fixture(), default);
            var bytes = await File.ReadAllBytesAsync(path);
            Check(!Encoding.UTF8.GetString(bytes).Contains("test-session-token") &&
                  !Encoding.UTF8.GetString(bytes).Contains("11111111"), "DPAPI no plaintext token/config");
            var restored = await store.LoadAsync(default);
            Check(restored.Session?.Nickname == "nox_demo" && restored.Session.Servers[0].Config == Link, "DPAPI round trip");
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            try { await store.LoadAsync(default); throw new Exception("corrupt store accepted"); }
            catch (NoxException) { Check(new FileInfo(path).Length == 3, "corrupt store not overwritten"); }
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(folder);
        }
    }
    private static void RenderAndTestPresentation()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/NoxVpn;component/Themes/Controls.xaml")
        });
        ThemeManager.Apply(ThemeMode.Dark, false);
        TestMotionAndDrawing();
        TestControlSurfaces();
        if (Environment.GetCommandLineArgs().Contains("--pointer-ui")) TestRealPointerSurfaces();
        var memory = new MemoryStore(Fixture());
        var engine = new FakeEngine();
        var model = new MainViewModel(new FakeDirectory(), memory, engine, new FakePlatform());
        var window = new MainWindow(model, animations: false);
        model.InitializeAsync().GetAwaiter().GetResult();
        Check(model.SelectedName == "Германия" && model.Status == "Отключено", "presentation loads actual selection");
        Check(model.CurrentPage == Nox.Desktop.Presentation.Page.Connection, "startup keeps connection page");
        var root = (FrameworkElement)window.Content;
        var output = Path.Combine(FindRoot(), "artifacts", "design-renders");
        Directory.CreateDirectory(output);
        void Render(string name)
        {
            PumpBindings();
            root.Measure(new Size(1240, 820));
            root.Arrange(new Rect(0, 0, 1240, 820));
            root.UpdateLayout();
            PumpBindings();
            foreach (var plate in Descendants(root).OfType<ConnectPlate>())
            {
                Check(plate.Phase == model.Phase, "plate phase binding");
                plate.BeginAnimation(ConnectPlate.PhaseMixProperty, null); plate.PhaseMix = model.Connected ? 1 : 0;
                plate.BeginAnimation(ConnectPlate.AngleProperty, null); plate.Angle = model.Connected ? .8 : -1.6;
            }
            var pages = (Grid)window.FindName("PageHost");
            Check(pages.Children.OfType<FrameworkElement>().Count(child => child.Visibility == Visibility.Visible) == 1, "exactly one page visible");
            var bitmap = new RenderTargetBitmap(1240, 820, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(output, name + ".png"));
            encoder.Save(stream);
            Check(stream.Length > 10_000, "render " + name);
        }
        Render("connection-dark");
        model.Search = "Amsterdam";
        Check(model.FilteredServers.Cast<object>().Count() == 1, "server search");
        model.Search = "";
        model.Navigate(Nox.Desktop.Presentation.Page.Servers); Render("servers-dark");
        model.Navigate(Nox.Desktop.Presentation.Page.Settings); Render("settings-dark");
        model.Navigate(Nox.Desktop.Presentation.Page.Profile); Render("profile-dark");
        model.Navigate(Nox.Desktop.Presentation.Page.Connection);
        engine.Emit(new(TunnelPhase.Connected, "Xray", "TUN и соединение проверены", DateTimeOffset.UtcNow.AddSeconds(-3782)));
        Check(model.Status == "Подключено" && model.PrimaryLabel == "Отключить", "connected state comes from engine");
        model.SetPresentationActive(false);
        Check(!model.IsSessionTimerRunning, "session UI timer pauses while window is hidden");
        model.SetPresentationActive(true);
        Check(model.IsSessionTimerRunning, "session UI timer resumes without reconnecting");
        model.Navigate(Nox.Desktop.Presentation.Page.Settings);
        Check(!model.IsSessionTimerRunning, "session UI timer does not tick on other pages");
        model.Navigate(Nox.Desktop.Presentation.Page.Connection);
        Render("connected-dark");
        engine.Emit(new(TunnelPhase.Idle));
        ThemeManager.Apply(ThemeMode.Light, false); Render("connection-light");
        ThemeManager.Apply(ThemeMode.Midnight, false); Render("connection-midnight");
        Check(engine.ConnectCalls == 0, "UI render never starts VPN");
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        model.PreferredCore = CorePreference.Xray;
        model.ExcludedAppsText = @"C:\Apps\Browser.exe";
        model.AutomaticUpdates = false;
        model.SaveSettingsCommand.Execute(null);
        PumpUntil(() => memory.State.Settings.Core == CorePreference.Xray);
        Check(model.Engine == "Xray", "saved preferred core drives idle engine label");
        Check(memory.State.Settings.ExcludedApps?.Single() == @"C:\Apps\Browser.exe" &&
            !memory.State.Settings.AutomaticUpdates, "split exclusions and update preference persist together");
        model.PreferredCore = CorePreference.Hiddify;
        model.SaveSettingsCommand.Execute(null);
        PumpUntil(() => memory.State.Settings.Core == CorePreference.Hiddify);
        Check(model.Engine == "Hiddify", "Hiddify choice persisted");
        model.Navigate(Nox.Desktop.Presentation.Page.Servers);
        memory.SaveGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        model.SelectServerCommand.Execute(model.Servers[1]);
        Check(model.Servers[1].Selected && model.Servers[1].Pending, "selection feedback immediate");
        PumpUntil(() => memory.WaitingSave);
        Check(model.CurrentPage == Nox.Desktop.Presentation.Page.Servers && model.SelectedName == "Германия",
            "selection waits for persistence acknowledgement");
        memory.SaveGate!.SetResult();
        PumpUntil(() => model.SelectedName == "Нидерланды" && !model.Servers[1].Pending);
        Check(memory.State.SelectedId == "two" && model.CurrentPage == Nox.Desktop.Presentation.Page.Connection,
            "selection commits before navigation");
        model.Navigate(Nox.Desktop.Presentation.Page.Servers);
        model.SelectServerCommand.Execute(model.Servers[0]);
        model.Navigate(Nox.Desktop.Presentation.Page.Settings);
        PumpUntil(() => model.Servers.All(r => !r.Pending));
        Check(memory.State.SelectedId == "two" && model.CurrentPage == Nox.Desktop.Presentation.Page.Settings,
            "navigation cancels queued selection without redirect");
        model.Navigate(Nox.Desktop.Presentation.Page.Servers);
        memory.FailNextSave = true;
        model.SelectServerCommand.Execute(model.Servers[0]);
        PumpUntil(() => !model.Servers[0].Pending);
        Check(model.SelectedName == "Нидерланды" && model.Servers[1].Selected &&
              model.CurrentPage == Nox.Desktop.Presentation.Page.Servers, "failed save preserves actual selection");
        model.PrimaryCommand.Execute(null);
        Check(engine.ConnectCalls == 1 && model.IsProxyMode,
            "non-admin presentation connects in system proxy mode without requesting TUN");
        engine.Emit(new(TunnelPhase.Connected, "Xray", "", DateTimeOffset.UtcNow));
        model.PrimaryCommand.Execute(null);
        Check(engine.DisconnectCalls == 1, "disconnect has no artificial delay");
        model.DisposeAsync().AsTask().GetAwaiter().GetResult();
        TestRapidNavigation(app);
        TestWindowLifetime(app);
        SynchronizationContext.SetSynchronizationContext(previousContext);
    }
    private static void PumpUntil(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!done())
        {
            if (DateTime.UtcNow >= deadline) throw new Exception("Presentation operation timed out");
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.Background,
                (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }
        PumpBindings();
    }
    private static void PumpBindings()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
    private static void ValidateNative()
    {
        NativeVerifier.VerifyAsync(default).GetAwaiter().GetResult();
        Check(true, "native SHA-256 manifest");
        using (NativeVerifier.AcquireAsync(default).GetAwaiter().GetResult())
        {
            var denied = false;
            try { using var write = File.Open(Path.Combine(NativeVerifier.NativeDirectory, "xray.exe"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
            catch (IOException) { denied = true; }
            Check(denied, "verified binaries cannot be replaced while leased");
            Native("HiddifyCore.exe", ["version"]);
        }
        var folder = Path.Combine(FindRoot(), "artifacts", "config-checks");
        Directory.CreateDirectory(folder);
        using var keys = JsonDocument.Parse(Native("HiddifyCore.exe", ["vlessenc", "--json"]));
        var encryption = keys.RootElement.GetProperty("encryption").GetString()!;
        var links = new[] {
            Link,
            Link.Replace("security=tls&sni=example.org", "security=reality&sni=example.org&pbk=CQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA&sid=abcd"),
            Link.Replace("security=tls", "type=grpc&serviceName=nox&security=tls"),
            Link.Replace("security=tls", "type=xhttp&path=%2Fnox&security=tls"),
            "trojan://synthetic-password@example.org:443?security=tls&type=ws&path=%2Fws",
            "ss://" + Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-128-gcm:synthetic-password")) + "@example.org:443",
            Link.Replace("#Test", "&encryption=" + Uri.EscapeDataString(encryption)),
            Link.Replace("security=tls", "type=xhttp&extra=" + Uri.EscapeDataString("{\"noGRPCHeader\":true,\"scMaxEachPostBytes\":1000000}") + "&security=tls"),
            Link.Replace("security=tls", "type=raw&headerType=http&host=example.org&path=%2Fnox&security=tls"),
            Link.Replace("security=tls", "type=grpc&serviceName=nox&authority=example.org&mode=multi&security=tls")
        };
        for (var i = 0; i < links.Length; i++)
        {
            var link = ProxyLink.Parse(links[i]);
            var xray = Path.Combine(folder, $"xray-{i}.json");
            File.WriteAllText(xray, CoreConfiguration.Xray(link, "93.184.216.34", 10888, "test-user", "test-password"));
            Native("xray.exe", ["run", "-test", "-config", xray]);
            var adapter = Path.Combine(folder, $"adapter-{i}.json");
            File.WriteAllText(adapter, CoreConfiguration.Tun(link, "93.184.216.34", new(ExcludedApps: [@"C:\Apps\Browser.exe"]), 10888, "test-user", "test-password"));
            Native("sing-box.exe", ["check", "-c", adapter]);
            if (link.SupportsFallback)
            {
                var fallback = Path.Combine(folder, $"fallback-{i}.json");
                File.WriteAllText(fallback, CoreConfiguration.Tun(link, "93.184.216.34", new(ExcludedApps: [@"C:\Apps\Browser.exe"])));
                Native("sing-box.exe", ["check", "-c", fallback]);
            }
            var input = Path.Combine(folder, $"hiddify-{i}.txt");
            var parsed = Path.Combine(folder, $"hiddify-parsed-{i}.json");
            File.WriteAllText(input, links[i]);
            Native("HiddifyCore.exe", ["parse", input, "-o", parsed]);
            if (!link.SupportsHiddify)
            {
                Check(CorePlan.For(link, new()).SequenceEqual(new[] { "Xray" }), "Xray-only gRPC not silently downgraded by Hiddify parser");
                continue;
            }
            var content = CoreConfiguration.HiddifyTun(File.ReadAllText(parsed), link, "93.184.216.34", new(ExcludedApps: [@"C:\Apps\Browser.exe"]));
            var tunPath = Path.Combine(folder, $"hiddify-tun-{i}.json");
            File.WriteAllText(tunPath, content);
            Native("HiddifyCore.exe", ["parse", tunPath, "-o", Path.Combine(folder, $"hiddify-checked-{i}.json")]);
            using var config = JsonDocument.Parse(content);
            if (link.Protocol == "vless")
                Check((config.RootElement.GetProperty("outbounds")[0].TryGetProperty("encryption", out var enc) ? enc.GetString() : "none")
                    == link.Option("encryption", "none"), "Hiddify preserves VLESS encryption");
            Check(config.RootElement.GetProperty("inbounds").GetArrayLength() == 1 &&
                config.RootElement.GetProperty("inbounds")[0].GetProperty("type").GetString() == "tun" &&
                !config.RootElement.TryGetProperty("experimental", out _), "Hiddify controlled TUN without API listeners");
        }
    }
    private static string Native(string name, string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(NativeVerifier.NativeDirectory, name))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = NativeVerifier.NativeDirectory
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15_000)) { process.Kill(true); throw new Exception("Native check timed out"); }
        if (process.ExitCode != 0) throw new Exception("Synthetic config check failed: " + stderr.Result + stdout.Result);
        Check(true, name + " offline config check");
        return stdout.Result;
    }
    private static void TestMotionAndDrawing()
    {
        var plate = new ConnectPlate { Width = 560, Height = 244, Phase = TunnelPhase.Connecting, Label = "Отменить" };
        Motion.SetEnabled(plate, false);
        plate.Measure(new Size(560, 244)); plate.Arrange(new Rect(0, 0, 560, 244));
        var route = new RouteTrace { Width = 560, Height = 98, Phase = TunnelPhase.Connecting };
        Motion.SetEnabled(route, false);
        route.Measure(new Size(560, 98)); route.Arrange(new Rect(0, 0, 560, 98));
        static Action<DrawingContext> Renderer(FrameworkElement element) =>
            (Action<DrawingContext>)element.GetType().GetMethod("OnRender",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .CreateDelegate(typeof(Action<DrawingContext>), element);
        var drawPlate = Renderer(plate);
        var drawRoute = Renderer(route);
        var visual = new DrawingVisual();
        void Frame()
        {
            using var context = visual.RenderOpen();
            drawPlate(context);
            drawRoute(context);
        }
        Frame();
        var layouts = plate.TextLayoutBuilds + route.TextLayoutBuilds;
        var shapes = plate.ShapeBuilds;
        var artwork = route.ArtworkBuilds;
        var face = plate.ArtworkBuilds;
        var allocation = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 120; i++)
        {
            plate.Sweep = i * 3d;
            plate.Travel = (Math.Sin(i / 20d) + 1) / 2;
            plate.Shine = i / 60d;
            route.Progress = i / 120d;
            Frame();
        }
        clock.Stop();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocation;
        Check(layouts == plate.TextLayoutBuilds + route.TextLayoutBuilds,
            "120 animation frames reuse text layouts instead of reshaping glyphs");
        Check(shapes == plate.ShapeBuilds && artwork == route.ArtworkBuilds && face == plate.ArtworkBuilds,
            "press, sheen and route progress reuse cached vector artwork");
        plate.PhaseMix = .5;
        Frame();
        Check(layouts == plate.TextLayoutBuilds + route.TextLayoutBuilds,
            "connection color tween reuses the same text layouts");
        plate.Label = "Подключить";
        Frame();
        Check(plate.TextLayoutBuilds + route.TextLayoutBuilds > layouts, "changed action text invalidates its layout");
        Console.WriteLine($"INFO drawing commands: 120 synthetic frames / {clock.Elapsed.TotalMilliseconds:F1} ms / {bytes / 120} managed bytes per frame (not GPU frame time)");

        var holder = new StackPanel();
        holder.Children.Add(plate); holder.Children.Add(route);
        var window = new Window { Content = holder, Width = 640, Height = 440, ShowInTaskbar = false };
        Motion.SetEnabled(window, true);
        Motion.SetEnabled(plate, true);
        Motion.SetEnabled(route, true);
        window.Show(); PumpBindings();
        Check(!SystemParameters.ClientAreaAnimation || plate.HasPendingAnimation && route.HasPendingAnimation,
            "visible pending indicators use the normal compositor cadence");
        window.Hide(); PumpBindings();
        Check(!plate.HasPendingAnimation && !route.HasPendingAnimation, "hiding window detaches all repeating indicator animations");
        window.Show(); PumpBindings();
        plate.Phase = TunnelPhase.Connected;
        PumpFor(TimeSpan.FromMilliseconds(550));
        Check(Math.Abs(plate.PhaseMix - 1) < .001 && Math.Abs(plate.Angle - .8) < .001,
            "connected button keeps its final color and angle after animation completes");
        plate.Phase = TunnelPhase.Stopping;
        PumpFor(TimeSpan.FromMilliseconds(500));
        plate.Phase = TunnelPhase.Idle;
        PumpFor(TimeSpan.FromMilliseconds(500));
        Check(Math.Abs(plate.PhaseMix) < .001 && Math.Abs(plate.Angle + 1.6) < .001 &&
            !plate.HasPendingAnimation, "disconnect completes without stale connected color or spinner");
        plate.Phase = TunnelPhase.Preparing;
        plate.Phase = TunnelPhase.Connecting;
        plate.Phase = TunnelPhase.Connected;
        plate.Phase = TunnelPhase.Idle;
        PumpFor(TimeSpan.FromMilliseconds(500));
        Check(Math.Abs(plate.PhaseMix) < .001 && Math.Abs(plate.Angle + 1.6) < .001,
            "rapid connect/cancel replaces old animation endpoints");
        window.Hide();
        plate.Phase = TunnelPhase.Connected;
        window.Show(); PumpFor(TimeSpan.FromMilliseconds(500));
        Check(Math.Abs(plate.PhaseMix - 1) < .001 && Math.Abs(plate.Angle - .8) < .001,
            "connection completed on hidden page is correct when shown again");
        Motion.SetEnabled(window, false);
        // Local values were used above for the isolated draw checks.
        plate.ClearValue(Motion.EnabledProperty); route.ClearValue(Motion.EnabledProperty);
        Check(!plate.HasPendingAnimation && !route.HasPendingAnimation, "reduced motion stops repeating indicators immediately");
        window.Close();

        var scroll = new SmoothScrollViewer { Content = new Border { Height = 2000, Background = Brushes.Black } };
        var scrollingWindow = new Window { Content = scroll, Width = 400, Height = 300, ShowInTaskbar = false };
        scrollingWindow.Show(); PumpBindings();
        void Wheel(int delta) => scroll.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(
            System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, delta)
            { RoutedEvent = System.Windows.Input.Mouse.MouseWheelEvent });
        var wheelStep = SystemParameters.WheelScrollLines < 0 ? scroll.ViewportHeight : SystemParameters.WheelScrollLines * 18d;
        var scrollTarget = Math.Min(scroll.ScrollableHeight, wheelStep * 2);
        Wheel(-120); Wheel(-120);
        PumpUntil(() => Math.Abs(scroll.VerticalOffset - scrollTarget) < 1);
        Check(scroll.VerticalOffset <= scrollTarget + 1, "successive wheel events accumulate a smooth pixel-scroll destination");
        PumpFor(TimeSpan.FromMilliseconds(250));
        Check(Math.Abs(scroll.VerticalOffset - scrollTarget) < 1, "wheel destination remains after animation expires");
        scroll.Visibility = Visibility.Collapsed; PumpBindings();
        scroll.Visibility = Visibility.Visible; PumpBindings();
        Check(Math.Abs(scroll.VerticalOffset - scrollTarget) < 1, "page collapse/show retains scroll offset");
        Motion.SetEnabled(scrollingWindow, false);
        Wheel(-120); PumpBindings();
        Check(SystemParameters.WheelScrollLines == 0 || scroll.VerticalOffset > scrollTarget - 1,
            "reduced motion keeps native wheel scrolling functional");
        var bar = Descendants(scroll).OfType<System.Windows.Controls.Primitives.ScrollBar>()
            .First(b => b.Orientation == Orientation.Vertical && b.Visibility == Visibility.Visible);
        var thumb = Descendants(bar).OfType<System.Windows.Controls.Primitives.Thumb>().First();
        var beforeDrag = scroll.VerticalOffset;
        thumb.RaiseEvent(new System.Windows.Controls.Primitives.DragStartedEventArgs(0, 0)
            { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragStartedEvent });
        thumb.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(0, 20)
            { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragDeltaEvent });
        thumb.RaiseEvent(new System.Windows.Controls.Primitives.DragCompletedEventArgs(0, 20, false)
            { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragCompletedEvent });
        PumpBindings();
        Check(scroll.VerticalOffset > beforeDrag + 1, "themed scrollbar thumb still scrolls content when dragged");
        scrollingWindow.Close();

        var batch = new RangeObservableCollection<int>();
        var changes = 0;
        batch.CollectionChanged += (_, _) => changes++;
        batch.ReplaceAll(Enumerable.Range(0, 100));
        Check(changes == 1 && batch.Count == 100, "server batch rebuild raises one collection reset, not 100 refreshes");
    }

    private static void TestControlSurfaces()
    {
        var normal = new Button { Content = "Название кнопки", Width = 320, Height = 64, Padding = new Thickness(24, 12, 24, 12) };
        var nav = new Button { Content = "Настройки", Width = 320, Height = 52,
            Style = (Style)Application.Current.FindResource("Nav") };
        var quiet = new Button { Content = "Импортировать из буфера", Width = 320, Height = 48,
            HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 12, 4, 12),
            Style = (Style)Application.Current.FindResource("Quiet") };
        var card = new Button { Content = new TextBlock { Text = "Название сервера", FontSize = 20 }, Width = 320,
            Height = 112, Padding = new Thickness(20, 18, 20, 18), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var combo = new ComboBox { Width = 320, ItemsSource = new[] {
            new CoreChoice(CorePreference.Hiddify, "Hiddify"), new CoreChoice(CorePreference.Xray, "Xray"),
            new CoreChoice(CorePreference.SingBox, "sing-box") }, DisplayMemberPath = "Label", SelectedIndex = 0 };
        var check = new CheckBox { Content = "Автоматический резерв", IsChecked = true, Width = 320 };
        var content = new StackPanel { Margin = new Thickness(20) };
        var buttons = new[] { normal, nav, quiet, card };
        foreach (var button in buttons) { button.Margin = new Thickness(0, 0, 0, 12); content.Children.Add(button); }
        content.Children.Add(combo); content.Children.Add(check);
        var backdrop = new Border { Child = content };
        backdrop.SetResourceReference(Border.BackgroundProperty, "BackgroundBrush");
        var window = new Window { Width = 440, Height = 640, Content = backdrop, ShowInTaskbar = false };
        window.Show(); PumpBindings();
        foreach (var button in buttons)
        {
            button.ApplyTemplate();
            var frame = (Border)button.Template.FindName("Frame", button);
            var hover = (Border)button.Template.FindName("Hover", button);
            Check(Math.Abs(hover.ActualWidth - (frame.ActualWidth - frame.BorderThickness.Left - frame.BorderThickness.Right)) < 1 &&
                Math.Abs(hover.ActualHeight - (frame.ActualHeight - frame.BorderThickness.Top - frame.BorderThickness.Bottom)) < 1,
                "hover covers the entire control, including padded label area: " + button.Height);
            Check(VisualStateManager.GoToState(button, "MouseOver", false), "button declares a native MouseOver visual state");
        }
        PumpFor(TimeSpan.FromMilliseconds(220));
        Check(buttons.All(button => ((Border)button.Template.FindName("Hover", button)).Opacity > .07),
            "hover feedback remains visible after transition");
        normal.IsEnabled = false;
        PumpFor(TimeSpan.FromMilliseconds(160));
        Check(((Border)normal.Template.FindName("Hover", normal)).Opacity < .001,
            "disabling a hovered action clears its highlight");
        normal.IsEnabled = true;
        VisualStateManager.GoToState(quiet, "Normal", false);
        PumpFor(TimeSpan.FromMilliseconds(160));
        Check(((Border)quiet.Template.FindName("Hover", quiet)).Opacity < .001,
            "native Normal visual state clears hover without mouse handlers");
        VisualStateManager.GoToState(quiet, "MouseOver", false);
        PumpFor(TimeSpan.FromMilliseconds(200));

        var folder = Path.Combine(FindRoot(), "artifacts", "design-renders");
        Directory.CreateDirectory(folder);
        void Capture(string name, FrameworkElement element)
        {
            element.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth),
                (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(element);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, name + ".png"));
            encoder.Save(file);
        }
        Capture("controls-hover-dark", backdrop);
        Check(Descendants(combo).OfType<TextBlock>().Any(t => t.Text == "Hiddify"),
            "combo selection respects DisplayMemberPath rather than record ToString");
        var comboPeer = new System.Windows.Automation.Peers.ComboBoxAutomationPeer(combo);
        var expand = (System.Windows.Automation.Provider.IExpandCollapseProvider)comboPeer.GetPattern(
            System.Windows.Automation.Peers.PatternInterface.ExpandCollapse);
        expand.Expand(); PumpBindings();
        var popup = (System.Windows.Controls.Primitives.Popup)combo.Template.FindName("PART_Popup", combo);
        Check(popup.IsOpen && popup.Child.RenderSize.Width >= combo.ActualWidth - 1,
            "combo dropdown matches field width instead of shrinking around selected name");
        combo.SelectedIndex = 1;
        Check(combo.SelectedItem is CoreChoice { Value: CorePreference.Xray }, "themed combo retains native selection behavior");
        if (popup.Child is FrameworkElement dropdown) Capture("combo-dropdown-dark", dropdown);
        combo.Focus();
        combo.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(combo), Environment.TickCount, System.Windows.Input.Key.Escape)
            { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
        PumpBindings();
        Check(!combo.IsDropDownOpen && !popup.IsOpen, "Escape closes themed dropdown without trapping keyboard focus");
        var checkPeer = new System.Windows.Automation.Peers.CheckBoxAutomationPeer(check);
        var toggle = (System.Windows.Automation.Provider.IToggleProvider)checkPeer.GetPattern(
            System.Windows.Automation.Peers.PatternInterface.Toggle);
        toggle.Toggle();
        Check(check.IsChecked == false, "themed checkbox preserves native accessibility toggle");
        toggle.Toggle();
        ThemeManager.Apply(ThemeMode.Light, false); PumpBindings();
        Capture("controls-hover-light", backdrop);
        window.Close();
        ThemeManager.Apply(ThemeMode.Dark, false);
    }

    private static void TestRealPointerSurfaces()
    {
        if (!GetCursorPos(out var original)) throw new Exception("Interactive desktop unavailable for pointer test");
        var foreground = GetForegroundWindow();
        var first = new Button { Content = "Проверка наведения", Width = 400, Height = 64, Margin = new Thickness(12) };
        var second = new Button { Content = "Карточка сервера", Width = 400, Height = 112, Margin = new Thickness(12) };
        var plate = new ConnectPlate { Width = 400, Height = 244 };
        var stack = new StackPanel(); stack.Children.Add(first); stack.Children.Add(second); stack.Children.Add(plate);
        var window = new Window { Content = stack, Width = 460, Height = 650, Left = 80, Top = 40,
            WindowStartupLocation = WindowStartupLocation.Manual, Topmost = true, ShowInTaskbar = false };
        static double Glow(Button button) => ((Border)button.Template.FindName("Hover", button)).Opacity;
        static void Move(FrameworkElement element, Point local)
        {
            var screen = element.PointToScreen(local);
            var point = new NativePoint { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };
            if (PresentationSource.FromVisual(element) is System.Windows.Interop.HwndSource source)
                LogicalToPhysicalPointForPerMonitorDPI(source.Handle, ref point);
            if (!SetCursorPos(point.X, point.Y)) throw new Exception("SetCursorPos failed");
            System.Windows.Input.Mouse.Synchronize();
        }
        static void MouseButton(uint flags)
        {
            var input = new NativeInput { Mouse = new NativeMouseInput { Flags = flags } };
            if (SendInput(1, [input], System.Runtime.InteropServices.Marshal.SizeOf<NativeInput>()) != 1)
                throw new Exception("SendInput denied");
        }
        try
        {
            window.Show(); window.Activate(); PumpBindings();
            Move(first, new Point(200, 32)); PumpFor(TimeSpan.FromMilliseconds(220));
            Check(first.IsMouseOver && Glow(first) > .05, "real pointer highlights full button");
            MouseButton(0x0002); PumpFor(TimeSpan.FromMilliseconds(130));
            Check(first.IsPressed, "real mouse press reaches only test button");
            Check(first.InputHitTest(new Point(1, first.ActualHeight / 2)) is not null,
                "press feedback must not shrink the pointer hit area");
            Move(first, new Point(1, first.ActualHeight / 2)); PumpFor(TimeSpan.FromMilliseconds(150));
            Check(first.IsMouseOver && first.IsPressed, "pressed button remains stable at its inside edge");
            MouseButton(0x0004);
            Move(second, new Point(200, 50)); PumpFor(TimeSpan.FromMilliseconds(220));
            Check(!first.IsMouseOver && Glow(first) < .001 && second.IsMouseOver && Glow(second) > .05,
                "real pointer transfer clears previous card highlight");
            for (var i = 0; i < 6; i++)
            {
                Move(first, new Point(200, 32)); PumpFor(TimeSpan.FromMilliseconds(15));
                Move(second, new Point(200, 50)); PumpFor(TimeSpan.FromMilliseconds(15));
            }
            Move(window, new Point(4, 4)); PumpFor(TimeSpan.FromMilliseconds(240));
            Check(Glow(first) < .001 && Glow(second) < .001, "rapid real-pointer crossings leave no ghost highlights");
            Move(first, new Point(200, 32)); PumpFor(TimeSpan.FromMilliseconds(180));
            first.IsEnabled = false; PumpFor(TimeSpan.FromMilliseconds(180));
            Check(Glow(first) < .001, "disabled hovered button cannot retain a highlight");
            first.IsEnabled = true;
            System.Windows.Input.Mouse.Synchronize(); PumpFor(TimeSpan.FromMilliseconds(200));
            Check(first.IsMouseOver && Glow(first) > .05, "reenabling under stationary pointer recomputes hover state");
            window.Hide(); PumpFor(TimeSpan.FromMilliseconds(150));
            window.Show(); window.Activate(); System.Windows.Input.Mouse.Synchronize();
            PumpFor(TimeSpan.FromMilliseconds(200));
            Check(first.IsMouseOver && Glow(first) > .05, "showing window under stationary pointer restores native hover");
            Move(plate, new Point(200, 120)); PumpFor(TimeSpan.FromMilliseconds(150));
            MouseButton(0x0002); PumpFor(TimeSpan.FromMilliseconds(150));
            Check(plate.IsPressed && plate.InputHitTest(new Point(1, plate.ActualHeight / 2)) is not null,
                "animated connection plate retains a fixed full-sized hit surface");
            Move(plate, new Point(1, plate.ActualHeight / 2)); PumpFor(TimeSpan.FromMilliseconds(150));
            Check(plate.IsMouseOver && plate.IsPressed, "connection plate does not flicker at pressed edge");
            MouseButton(0x0004);
        }
        finally
        {
            SendInput(1, [new NativeInput { Mouse = new NativeMouseInput { Flags = 0x0004 } }],
                System.Runtime.InteropServices.Marshal.SizeOf<NativeInput>());
            window.Topmost = false; window.Close();
            SetCursorPos(original.X, original.Y);
            if (foreground != IntPtr.Zero) SetForegroundWindow(foreground);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeMouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeInput { public uint Type; public NativeMouseInput Mouse; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool LogicalToPhysicalPointForPerMonitorDPI(IntPtr window, ref NativePoint point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint SendInput(uint count, NativeInput[] input, int size);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);

    private static void TestRapidNavigation(Application app)
    {
        var model = new MainViewModel(new FakeDirectory(), new MemoryStore(Fixture()), new FakeEngine(), new FakePlatform());
        model.InitializeAsync().GetAwaiter().GetResult();
        var window = new MainWindow(model);
        window.Show(); PumpBindings();
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(1240, 820));
        root.Arrange(new Rect(0, 0, 1240, 820));
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 160; i++) model.Navigate((Nox.Desktop.Presentation.Page)(i % 4));
        model.Navigate(Nox.Desktop.Presentation.Page.Profile);
        PumpBindings();
        var pages = (Grid)window.FindName("PageHost");
        Check(pages.Children.OfType<FrameworkElement>().Count(c => c.Visibility == Visibility.Visible) == 1 &&
              model.CurrentPage == Nox.Desktop.Presentation.Page.Profile, "rapid navigation keeps exactly the final page");
        Check(window.FindName("TransitionOverlay") is null, "navigation never retains bitmap overlays");
        PumpUntil(() => Math.Abs(pages.Opacity - 1) < .001 &&
            Math.Abs(((TranslateTransform)pages.RenderTransform).X) < .001);
        Check(true, "navigation clocks settle to opaque unshifted page");
        PumpFor(TimeSpan.FromMilliseconds(350));
        var indicator = (TranslateTransform)window.FindName("NavPosition");
        double ExpectedTabY(Nox.Desktop.Presentation.Page page)
        {
            var host = (FrameworkElement)window.FindName("NavigationHost");
            var button = Descendants(host).OfType<Button>().Single(b => b.CommandParameter?.ToString() == page.ToString());
            Check(Math.Abs(((Border)window.FindName("NavIndicator")).ActualHeight - button.ActualHeight) < 1,
                "indicator height matches actual navigation button");
            return button.TranslatePoint(new Point(), host).Y;
        }
        Check(Math.Abs(indicator.Y - ExpectedTabY(model.CurrentPage)) < .001, "navigation indicator stays on selected tab after all clocks expire");
        foreach (var destination in new[] { Nox.Desktop.Presentation.Page.Connection,
            Nox.Desktop.Presentation.Page.Servers, Nox.Desktop.Presentation.Page.Settings,
            Nox.Desktop.Presentation.Page.Profile })
        {
            model.Navigate(destination);
            PumpFor(TimeSpan.FromMilliseconds(350));
            Check(Math.Abs(indicator.Y - ExpectedTabY(destination)) < .001,
                "selected tab remains stable: " + destination);
        }
        model.Navigate(Nox.Desktop.Presentation.Page.Settings); PumpFor(TimeSpan.FromMilliseconds(350));
        var settingsScroll = pages.Children.OfType<SmoothScrollViewer>().Single(v => v.Visibility == Visibility.Visible);
        settingsScroll.ScrollToVerticalOffset(400); PumpBindings();
        var rememberedOffset = settingsScroll.VerticalOffset;
        Check(rememberedOffset > 100, "settings scroll regression fixture is below page top");
        model.Navigate(Nox.Desktop.Presentation.Page.Profile); PumpFor(TimeSpan.FromMilliseconds(350));
        model.Navigate(Nox.Desktop.Presentation.Page.Settings); PumpFor(TimeSpan.FromMilliseconds(350));
        Check(Math.Abs(settingsScroll.VerticalOffset - rememberedOffset) < 1,
            "real settings page preserves scroll after tab round trip and transition completion");
        var combo = Descendants(settingsScroll).OfType<ComboBox>().First();
        combo.Focus(); combo.IsDropDownOpen = true; PumpBindings();
        model.Navigate(Nox.Desktop.Presentation.Page.Profile); PumpFor(TimeSpan.FromMilliseconds(250));
        Check(!combo.IsDropDownOpen && !combo.IsKeyboardFocusWithin,
            "leaving settings closes dropdown and clears focus on hidden controls");
        Check(Math.Abs(((TranslateTransform)pages.RenderTransform).X) < .001,
            "settings and profile do not slide under pointer while switching");
        Console.WriteLine($"INFO 160 rapid navigation changes: {clock.ElapsedMilliseconds} ms including animation settlement");
        model.DisposeAsync().AsTask().GetAwaiter().GetResult();
        window.ExitApplication();
        PumpUntil(() => !window.IsVisible);
    }
    private static void PumpFor(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void TestWindowLifetime(Application app)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var engine = new FakeEngine();
        var model = new MainViewModel(new FakeDirectory(), new MemoryStore(Fixture()), engine, new FakePlatform());
        var window = new MainWindow(model, animations: false);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();
        model.InitializeAsync().GetAwaiter().GetResult();
        PumpBindings();
        engine.Emit(new(TunnelPhase.Connected, "Hiddify"));
        window.WindowState = WindowState.Minimized;
        PumpBindings();
        Check(!window.IsVisible && engine.DisposeCalls == 0 && engine.DisconnectCalls == 0,
            "minimize hides to tray without disconnecting");
        window.RestoreFromTray();
        PumpBindings();
        Check(window.IsVisible && window.WindowState == WindowState.Normal, "tray restore shows existing window");
        Check(Motion.GetActive(window), "tray restore re-enables animation and session presentation");
        window.Close();
        window.Close();
        PumpBindings();
        Check(!closed && !window.IsVisible && engine.DisposeCalls == 0 && engine.DisconnectCalls == 0,
            "title close keeps tray and VPN alive rather than exiting");
        window.RestoreFromTray();
        PumpBindings();
        Check(window.IsVisible && !closed, "window can be restored after title close");
        engine.DisposeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        window.ExitApplication();
        window.ExitApplication();
        Check(!closed && engine.DisposeCalls == 1, "close waits for tunnel cleanup; repeated close cannot bypass it");
        engine.DisposeGate.SetResult();
        PumpUntil(() => closed);
        Check(engine.DisposeCalls == 1 && !window.IsVisible, "window closes only after disposal acknowledgement");
        model.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Check(engine.DisposeCalls == 1, "successful disposal is idempotent");

        var failing = new FakeEngine { FailDisposeOnce = true };
        var retry = new MainViewModel(new FakeDirectory(), new MemoryStore(Fixture()), failing, new FakePlatform());
        retry.InitializeAsync().GetAwaiter().GetResult();
        try { retry.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw new Exception("Failed dispose accepted"); }
        catch (IOException) { Check(true, "shutdown failure is propagated, not claimed successful"); }
        retry.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Check(failing.DisposeCalls == 2, "shutdown can retry after failed cleanup");
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }
    private static string FindRoot()
    {
        var directory = new DirectoryInfo(Environment.CurrentDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Nox.Desktop.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? Environment.CurrentDirectory;
    }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
    private sealed class FakeProxySettings(ProxySettings initial) : IProxySettingsAccessor
    {
        public ProxySettings Current = initial;
        public int Writes;
        public ProxySettings Read() => Current;
        public void Write(ProxySettings settings) { Writes++; Current = settings; }
    }
    private sealed class FakeProxyJournal : IProxyJournal
    {
        public ProxyLeaseRecord? Record;
        public bool FailSave;
        public ProxyLeaseRecord? Load() => Record;
        public void Save(ProxyLeaseRecord record) { if (FailSave) throw new IOException("Synthetic backup failure"); Record = record; }
        public void Delete() => Record = null;
    }
    private sealed class MemoryStore(SavedState initial) : IStateStore
    {
        public SavedState State = initial;
        public Task<SavedState> LoadAsync(CancellationToken cancellation) => Task.FromResult(State);
        public TaskCompletionSource? SaveGate;
        public bool WaitingSave, FailNextSave;
        public async Task SaveAsync(SavedState state, CancellationToken cancellation)
        {
            if (SaveGate is { } gate)
            {
                WaitingSave = true;
                await gate.Task.WaitAsync(cancellation);
                SaveGate = null; WaitingSave = false;
            }
            if (FailNextSave) { FailNextSave = false; throw new IOException("Synthetic persistence failure"); }
            State = state;
        }
    }
    private sealed class FakeEngine : ITunnelEngine
    {
        public TunnelState State { get; private set; } = new(TunnelPhase.Idle);
        public event Action<TunnelState>? StateChanged;
        public int ConnectCalls;
        public int DisconnectCalls;
        public int DisposeCalls;
        public TaskCompletionSource? DisposeGate;
        public bool FailDisposeOnce;
        public Task ConnectAsync(ServerProfile profile, UserSettings settings, CancellationToken cancellation) { ConnectCalls++; return Task.CompletedTask; }
        public void Emit(TunnelState value) { State = value; StateChanged?.Invoke(value); }
        public Task DisconnectAsync() { DisconnectCalls++; Emit(new(TunnelPhase.Idle)); return Task.CompletedTask; }
        public async ValueTask DisposeAsync()
        {
            DisposeCalls++;
            if (DisposeGate is { } gate) await gate.Task;
            if (FailDisposeOnce) { FailDisposeOnce = false; throw new IOException("Synthetic shutdown failure"); }
            Emit(new(TunnelPhase.Idle));
        }
    }
    private sealed class FakePlatform : IDesktopPlatform
    {
        public bool IsAdministrator => false;
        public string ReadClipboard() => "";
        public bool RestartElevated() => throw new Exception("Unexpected elevation");
        public bool ConfirmRemove(string name) => true;
    }
    private sealed class FakeDirectory : IDirectoryClient
    {
        public Task<DirectorySession> OpenAsync(string endpoint, string nickname, CancellationToken cancellation) => throw new Exception("Unexpected API");
        public Task<DirectorySession> RefreshAsync(DirectorySession session, CancellationToken cancellation) => throw new Exception("Unexpected API");
        public Task LogoutAsync(DirectorySession session, CancellationToken cancellation) => throw new Exception("Unexpected API");
    }
}
