using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Nox.Domain;
using ThemeMode = Nox.Domain.ThemeMode;

namespace Nox.Desktop.Presentation;

public enum Page { Connection, Servers, Settings, Profile }
public sealed record CoreChoice(CorePreference Value, string Label);
public interface IDesktopPlatform
{
    bool IsAdministrator { get; }
    string ReadClipboard();
    bool RestartElevated();
    bool ConfirmRemove(string name);
    IEnumerable<string> SelectExcludedApplications() => [];
}

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IDirectoryClient directory;
    private readonly IStateStore store;
    private readonly ITunnelEngine tunnel;
    private readonly IDesktopPlatform platform;
    private readonly Dispatcher dispatcher;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim stateGate = new(1, 1);
    private CancellationTokenSource? selection;
    private readonly DispatcherTimer timer;
    private SavedState saved = SavedState.Empty;
    private UserSettings? activeSettings;
    private TunnelState connection = new(TunnelPhase.Idle);
    private ServerRow? selected;
    private Page page;
    private string search = "", notice = "", nickname = "", endpoint = "https://noxvpnapi.duckdns.org";
    private bool loading = true, directoryBusy;
    private bool disposed;
    private long navigationRevision;
    private bool presentationActive = true;
    private string dns = "1.1.1.1";
    private int mtu = 1500;
    private bool fallback = true;
    private CorePreference preferredCore;
    private string excludedAppsText = "", updateRepository = UserSettings.DefaultUpdateRepository;
    private bool automaticUpdates = true;
    public event Action? Navigating;
    public event Action? Navigated;
    public event Action<ThemeMode>? ThemeChanged;
    public RangeObservableCollection<ServerRow> Servers { get; } = [];
    public ICollectionView FilteredServers { get; }
    public IReadOnlyList<int> MtuOptions { get; } = [1280, 1400, 1500, 9000];
    public IReadOnlyList<string> DnsOptions { get; } = ["1.1.1.1", "8.8.8.8", "9.9.9.9"];
    public IReadOnlyList<CoreChoice> CoreOptions { get; } =
    [
        new(CorePreference.Auto, "Авто · Hiddify первым"), new(CorePreference.Hiddify, "Hiddify"),
        new(CorePreference.Xray, "Xray"), new(CorePreference.SingBox, "sing-box")
    ];
    public MainViewModel(IDirectoryClient directory, IStateStore store, ITunnelEngine tunnel,
        IDesktopPlatform platform, Dispatcher? dispatcher = null)
    {
        this.directory = directory; this.store = store; this.tunnel = tunnel; this.platform = platform;
        this.dispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;
        FilteredServers = CollectionViewSource.GetDefaultView(Servers);
        FilteredServers.Filter = o => o is ServerRow row && row.SearchText.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase);
        NavigateCommand = new RelayCommand(p => { if (Enum.TryParse<Page>(p?.ToString(), out var target)) Navigate(target); }, _ => !Loading);
        PrimaryCommand = new RelayCommand(_ => _ = PrimaryAsync(), _ => !Loading && connection.Phase != TunnelPhase.Stopping && (Busy || !DirectoryBusy && selection is null));
        SelectServerCommand = new AsyncCommand(SelectAsync, Error, _ => !Busy && !Loading && !DirectoryBusy && selection is null);
        OpenProfileCommand = new AsyncCommand(OpenProfileAsync, Error, _ => !Busy && !Loading && !DirectoryBusy && selection is null);
        RefreshCommand = new AsyncCommand(RefreshAsync, Error, _ => !Busy && !Loading && saved.Session is not null && !DirectoryBusy && selection is null);
        LogoutCommand = new AsyncCommand(LogoutAsync, Error, _ => !Busy && !Loading && !DirectoryBusy && selection is null);
        ImportCommand = new AsyncCommand(ImportAsync, Error, _ => !Busy && !Loading && !DirectoryBusy && selection is null);
        RemoveCommand = new AsyncCommand(RemoveAsync, Error, _ => !Busy && !Loading && !DirectoryBusy && selection is null);
        ThemeCommand = new AsyncCommand(ChangeThemeAsync, Error, _ => !Loading);
        SaveSettingsCommand = new AsyncCommand(SaveSettingsAsync, Error, _ => !Loading);
        ElevateCommand = new RelayCommand(_ => platform.RestartElevated(), _ => !platform.IsAdministrator && !Busy);
        DismissNoticeCommand = new RelayCommand(_ => Notice = "");
        BrowseExcludedCommand = new AsyncCommand(_ =>
        {
            var paths = SplitTunnel.Normalize(ExcludedAppsText.Split('\n').Concat(platform.SelectExcludedApplications()));
            ExcludedAppsText = string.Join(Environment.NewLine, paths);
            return Task.CompletedTask;
        }, Error);
        tunnel.StateChanged += TunnelChanged;
        timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Raise(nameof(SessionTime)), this.dispatcher);
        timer.Stop();
    }
    public ICommand NavigateCommand { get; }
    public ICommand PrimaryCommand { get; }
    public ICommand SelectServerCommand { get; }
    public ICommand OpenProfileCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand LogoutCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand ThemeCommand { get; }
    public ICommand SaveSettingsCommand { get; }
    public ICommand ElevateCommand { get; }
    public ICommand DismissNoticeCommand { get; }
    public ICommand BrowseExcludedCommand { get; }
    public string ExcludedAppsText { get => excludedAppsText; set => Set(ref excludedAppsText, value); }
    public string UpdateRepository { get => updateRepository; set => Set(ref updateRepository, value); }
    public bool AutomaticUpdates { get => automaticUpdates; set => Set(ref automaticUpdates, value); }
    public UserSettings StoredSettings => saved.Settings;
    public void ShowNotice(string text) => Notice = text;
    public Page CurrentPage => page;
    public ThemeMode CurrentTheme => saved.Settings.Theme;
    public string AppVersion => $"{typeof(MainViewModel).Assembly.GetName().Version?.ToString(3)} / WIN x64";
    public void SetPresentationActive(bool active)
    {
        presentationActive = active;
        UpdateSessionTimer();
        if (active) Raise(nameof(SessionTime));
    }
    private void UpdateSessionTimer()
    {
        if (!disposed && presentationActive && page == Page.Connection && Connected) timer.Start();
        else timer.Stop();
    }
    internal bool IsSessionTimerRunning => timer.IsEnabled;
    public bool Busy => connection.IsBusy;
    public bool Loading { get => loading; private set { if (Set(ref loading, value)) Update(); } }
    public bool DirectoryBusy { get => directoryBusy; private set { if (Set(ref directoryBusy, value)) Update(); } }
    public TunnelPhase Phase => connection.Phase;
    public bool Pending => Phase is TunnelPhase.Preparing or TunnelPhase.Connecting;
    public bool Connected => Phase == TunnelPhase.Connected;
    public bool HasSession => saved.Session is not null;
    public string Account => saved.Session is { } s ? "@" + s.Nickname : "Профиль не подключён";
    public string DisplayName => saved.Session?.DisplayName ?? "Локальные конфигурации";
    public string Count => Servers.Count.ToString("00");
    public ServerRow? Selected => selected;
    public string SelectedName => selected?.Name ?? "Сервер не выбран";
    public string SelectedCountry => selected?.Country ?? "—";
    public string SelectedDetail => selected?.Detail ?? "Добавьте конфигурацию или откройте профиль API";
    public string Notice { get => notice; private set { Set(ref notice, value); Raise(nameof(HasNotice)); } }
    public bool HasNotice => Notice.Length > 0;
    public string Search { get => search; set { if (Set(ref search, value)) FilteredServers.Refresh(); } }
    public string Nickname { get => nickname; set => Set(ref nickname, value); }
    public string Endpoint { get => endpoint; set => Set(ref endpoint, value); }
    public int Mtu { get => mtu; set => Set(ref mtu, value); }
    public string Dns { get => dns; set => Set(ref dns, value); }
    public bool Fallback { get => fallback; set => Set(ref fallback, value); }
    public CorePreference PreferredCore { get => preferredCore; set => Set(ref preferredCore, value); }
    public bool IsTunMode => platform.IsAdministrator;
    public bool IsProxyMode => !IsTunMode;
    public string ModeLabel => IsTunMode ? "TUN" : "Прокси";
    public string ModeDescription => IsTunMode ? "TUN направляет трафик устройства через VPN."
        : "Системный прокси без администратора. Работает только для приложений, использующих прокси Windows; UDP и игры могут обходить его.";
    public string Permission => IsTunMode ? "Администратор / TUN" : "Без администратора / системный прокси";
    public string Engine => connection.Engine.Length > 0 ? connection.Engine : saved.Settings.Core switch
    {
        CorePreference.Xray => "Xray", CorePreference.SingBox => "sing-box", _ => "Hiddify"
    };
    public string AppliedDns => (Busy ? activeSettings : null)?.Dns ?? saved.Settings.Dns;
    public int AppliedMtu => (Busy ? activeSettings : null)?.Mtu ?? saved.Settings.Mtu;
    public string EngineOrder
    {
        get
        {
            var settings = (Busy ? activeSettings : null) ?? saved.Settings;
            try
            {
                if (selected is not null) return string.Join(" → ", CorePlan.For(ProxyLink.Parse(selected.Profile.Config), settings));
            }
            catch (NoxException) { return "Проверьте параметры конфига"; }
            return settings.AutomaticFallback ? Engine + " → резерв" : Engine + " / без резерва";
        }
    }
    public string Status => Loading ? "Загрузка профилей" : Phase switch
    {
        TunnelPhase.Preparing => "Подготовка",
        TunnelPhase.Connecting => "Подключение",
        TunnelPhase.Connected => "Подключено",
        TunnelPhase.Stopping => "Отключение",
        TunnelPhase.Error => "Не подключилось",
        _ => "Отключено"
    };
    public string PrimaryLabel => Phase switch
    {
        TunnelPhase.Preparing or TunnelPhase.Connecting => "Отменить",
        TunnelPhase.Connected => "Отключить",
        TunnelPhase.Stopping => "Отключение…",
        _ => selected is null ? "Добавить конфиг" : "Подключить"
    };
    public string SessionTime => connection.ConnectedAt is { } since && Connected
        ? (DateTimeOffset.UtcNow - since).ToString(@"hh\:mm\:ss") : "— : — : —";
    public string ConnectionDetail => connection.Message.Length > 0 ? connection.Message : IsTunMode ? "TUN не запущен" : "Системный прокси не включён";
    public async Task InitializeAsync()
    {
        try
        {
            saved = await store.LoadAsync(lifetime.Token);
            if (string.IsNullOrWhiteSpace(saved.Settings.UpdateRepository) ||
                string.Equals(saved.Settings.UpdateRepository, UserSettings.LegacyAndroidRepository,
                    StringComparison.OrdinalIgnoreCase))
            {
                var migrated = saved.Settings with { UpdateRepository = UserSettings.DefaultUpdateRepository };
                await CommitAsync(s => s with { Settings = migrated }, lifetime.Token);
            }
            Nickname = saved.Session?.Nickname ?? "";
            Endpoint = saved.Session?.Endpoint ?? Endpoint;
            Mtu = saved.Settings.Mtu; Dns = saved.Settings.Dns; Fallback = saved.Settings.AutomaticFallback;
            PreferredCore = saved.Settings.Core;
            ExcludedAppsText = string.Join(Environment.NewLine, saved.Settings.ExcludedApps ?? []);
            UpdateRepository = saved.Settings.UpdateRepository;
            AutomaticUpdates = saved.Settings.AutomaticUpdates;
            ThemeChanged?.Invoke(saved.Settings.Theme);
            Raise(nameof(CurrentTheme));
            RebuildServers();
        }
        catch (Exception exception) { Error(exception); }
        finally { Loading = false; }
    }
    public void Navigate(Page target)
    {
        if (!Enum.IsDefined(target)) return;
        if (page == target) return;
        navigationRevision++;
        selection?.Cancel();
        Navigating?.Invoke();
        page = target; Raise(nameof(CurrentPage));
        UpdateSessionTimer();
        Navigated?.Invoke();
    }
    private void RebuildServers()
    {
        Servers.ReplaceAll((saved.Session?.Servers ?? []).Concat(saved.LocalProfiles).Select(p => new ServerRow(p)));
        selected = Servers.FirstOrDefault(r => r.Profile.Id == saved.SelectedId) ?? Servers.FirstOrDefault();
        foreach (var row in Servers) row.Selected = ReferenceEquals(row, selected);
        Update();
    }
    private async Task CommitAsync(Func<SavedState, SavedState> update, CancellationToken cancellation)
    {
        await stateGate.WaitAsync(cancellation);
        try
        {
            var next = update(saved);
            await store.SaveAsync(next, cancellation);
            saved = next;
        }
        finally { stateGate.Release(); }
    }
    private async Task SelectAsync(object? parameter)
    {
        if (parameter is not ServerRow row) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        selection = request;
        row.Pending = true;
        foreach (var item in Servers) item.Selected = ReferenceEquals(item, row);
        try
        {
            await Task.Delay(220, request.Token);
            await CommitAsync(s => s with { SelectedId = row.Profile.Id }, request.Token);
            selected = row; Update();
            if (!request.IsCancellationRequested) Navigate(Page.Connection);
        }
        finally
        {
            row.Pending = false;
            foreach (var item in Servers) item.Selected = ReferenceEquals(item, selected);
            selection = null; Update();
        }
    }
    private async Task PrimaryAsync()
    {
        try
        {
            if (Busy) { await tunnel.DisconnectAsync(); return; }
            if (selected is null) { Navigate(Page.Profile); return; }
            _ = ProxyLink.Parse(selected.Profile.Config);
            Notice = "";
            activeSettings = saved.Settings;
            await tunnel.ConnectAsync(selected.Profile, saved.Settings, lifetime.Token);
        }
        catch (Exception exception) { Error(exception); }
    }
    public async Task DisconnectAsync()
    {
        try { await tunnel.DisconnectAsync(); }
        catch (Exception exception) { Error(exception); }
    }
    private async Task OpenProfileAsync(object? _)
    {
        var requestedAt = navigationRevision;
        DirectoryBusy = true; Notice = "";
        try
        {
            var session = await directory.OpenAsync(Endpoint, Nickname, lifetime.Token);
            await CommitAsync(s => s with { Session = session, SelectedId = session.Servers.FirstOrDefault()?.Id ?? s.SelectedId }, lifetime.Token);
            RebuildServers();
            if (navigationRevision == requestedAt) Navigate(Page.Servers);
        }
        finally { DirectoryBusy = false; }
    }
    private async Task RefreshAsync(object? _)
    {
        if (saved.Session is not { } session) return;
        DirectoryBusy = true;
        try
        {
            var updated = await directory.RefreshAsync(session, lifetime.Token);
            await CommitAsync(s => s with { Session = updated }, lifetime.Token);
            RebuildServers(); Notice = "Список обновлён.";
        }
        catch (NoxException error) when (error.Code == "SESSION_EXPIRED")
        {
            await CommitAsync(s => s with { Session = null, SelectedId = s.LocalProfiles.FirstOrDefault()?.Id }, lifetime.Token);
            RebuildServers();
            throw;
        }
        finally { DirectoryBusy = false; }
    }
    private async Task LogoutAsync(object? _)
    {
        var old = saved.Session;
        await CommitAsync(s => s with { Session = null, SelectedId = s.LocalProfiles.FirstOrDefault()?.Id }, lifetime.Token);
        RebuildServers();
        Nickname = "";
        if (old is not null)
            try { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4)); await directory.LogoutAsync(old, timeout.Token); } catch { }
    }
    private async Task ImportAsync(object? _)
    {
        var text = platform.ReadClipboard().Trim();
        var parsed = ProxyLink.Parse(text);
        if (saved.LocalProfiles.Any(p => p.Config == text)) { Notice = "Этот конфиг уже добавлен."; return; }
        if (saved.LocalProfiles.Count >= 50) throw new NoxException("Можно сохранить до 50 локальных конфигов.");
        var profile = new ServerProfile("local:" + Guid.NewGuid().ToString("N"),
            parsed.Name.Length > 0 ? parsed.Name[..Math.Min(parsed.Name.Length, 64)] : parsed.Host,
            "", "", text, ProfileSource.Clipboard);
        await CommitAsync(s => s with { LocalProfiles = [.. s.LocalProfiles, profile], SelectedId = profile.Id }, lifetime.Token);
        RebuildServers(); Navigate(Page.Connection); Notice = "Конфиг импортирован.";
    }
    private async Task RemoveAsync(object? parameter)
    {
        if (parameter is not ServerRow row || row.Profile.Source != ProfileSource.Clipboard) return;
        if (!platform.ConfirmRemove(row.Name)) return;
        await CommitAsync(s => s with { LocalProfiles = s.LocalProfiles.Where(p => p.Id != row.Profile.Id).ToArray() }, lifetime.Token);
        RebuildServers();
    }
    private async Task ChangeThemeAsync(object? parameter)
    {
        if (!Enum.TryParse<ThemeMode>(parameter?.ToString(), out var mode)) return;
        await CommitAsync(s => s with { Settings = s.Settings with { Theme = mode } }, lifetime.Token);
        ThemeChanged?.Invoke(mode);
        Raise(nameof(CurrentTheme));
    }
    private async Task SaveSettingsAsync(object? _)
    {
        if (!MtuOptions.Contains(Mtu) || !DnsOptions.Contains(Dns)) throw new NoxException("Проверьте параметры туннеля.");
        if (!Enum.IsDefined(PreferredCore)) throw new NoxException("Выберите ядро.");
        var exclusions = SplitTunnel.Normalize(ExcludedAppsText.Split('\n'));
        if (!System.Text.RegularExpressions.Regex.IsMatch(UpdateRepository.Trim(), @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$"))
            throw new NoxException("Репозиторий обновлений указывается как owner/repo.");
        await CommitAsync(s => s with { Settings = s.Settings with { Mtu = Mtu, Dns = Dns,
            AutomaticFallback = Fallback, Core = PreferredCore, ExcludedApps = exclusions,
            AutomaticUpdates = AutomaticUpdates, UpdateRepository = UpdateRepository.Trim() } }, lifetime.Token);
        Notice = "Параметры сохранены. Применятся при следующем подключении.";
        Update();
    }
    private void TunnelChanged(TunnelState value)
    {
        if (!dispatcher.CheckAccess()) { _ = dispatcher.InvokeAsync(() => TunnelChanged(value)); return; }
        connection = value;
        UpdateSessionTimer();
        if (value.Phase == TunnelPhase.Error) Notice = value.Message;
        Update();
    }
    private void Error(Exception exception)
    {
        if (exception is OperationCanceledException) return;
        Notice = exception is NoxException ? exception.Message : "Не удалось выполнить действие. Проверьте соединение и доступ к файлам.";
    }
    private void Update()
    {
        foreach (var name in new[] { nameof(Status), nameof(Phase), nameof(Pending), nameof(Connected), nameof(Busy),
            nameof(PrimaryLabel), nameof(Selected), nameof(SelectedName), nameof(SelectedCountry), nameof(SelectedDetail),
            nameof(Account), nameof(DisplayName), nameof(HasSession), nameof(Count), nameof(Engine), nameof(SessionTime),
            nameof(ConnectionDetail), nameof(Permission), nameof(AppliedDns), nameof(AppliedMtu), nameof(EngineOrder) }) Raise(name);
        CommandManager.InvalidateRequerySuggested();
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        lifetime.Cancel(); selection?.Cancel(); timer.Stop();
        await tunnel.DisposeAsync();
        tunnel.StateChanged -= TunnelChanged;
        lifetime.Dispose();
        disposed = true;
    }
}
