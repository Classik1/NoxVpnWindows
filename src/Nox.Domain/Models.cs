namespace Nox.Domain;

public enum ProfileSource { Api, Clipboard }
public enum TunnelPhase { Idle, Preparing, Connecting, Connected, Stopping, Error }
public enum ThemeMode { System, Light, Dark, Midnight }
public enum CorePreference { Auto, Hiddify, Xray, SingBox }
public enum ConnectionMode { Tun, SystemProxy }
public sealed record ServerProfile(string Id, string Name, string CountryCode, string Location,
    string Config, ProfileSource Source = ProfileSource.Api)
{
    public override string ToString() => $"{Name} / {CountryCode}"; // Never format credentials.
}
public sealed record DirectorySession(string Endpoint, string Nickname, string DisplayName,
    string Token, long ExpiresAt, IReadOnlyList<ServerProfile> Servers)
{
    public override string ToString() => $"Profile @{Nickname}";
}
public sealed record UserSettings(ThemeMode Theme = ThemeMode.Dark, bool AutomaticFallback = true,
    int Mtu = 1500, string Dns = "1.1.1.1", CorePreference Core = CorePreference.Auto,
    string[]? ExcludedApps = null, bool AutomaticUpdates = true,
    string UpdateRepository = UserSettings.DefaultUpdateRepository)
{
    public const string DefaultUpdateRepository = "Classik1/NoxVpnWindows";
    public const string LegacyAndroidRepository = "Classik1/AndroidNoxVpn";
}
public sealed record SavedState(DirectorySession? Session, IReadOnlyList<ServerProfile> LocalProfiles,
    string? SelectedId, UserSettings Settings)
{
    public static SavedState Empty => new(null, [], null, new());
}
public sealed record TunnelState(TunnelPhase Phase, string Engine = "", string Message = "",
    DateTimeOffset? ConnectedAt = null, ConnectionMode Mode = ConnectionMode.Tun)
{
    public bool IsBusy => Phase is TunnelPhase.Preparing or TunnelPhase.Connecting or TunnelPhase.Connected or TunnelPhase.Stopping;
}
public interface IDirectoryClient
{
    Task<DirectorySession> OpenAsync(string endpoint, string nickname, CancellationToken cancellation);
    Task<DirectorySession> RefreshAsync(DirectorySession session, CancellationToken cancellation);
    Task LogoutAsync(DirectorySession session, CancellationToken cancellation);
}
public interface IStateStore
{
    Task<SavedState> LoadAsync(CancellationToken cancellation);
    Task SaveAsync(SavedState state, CancellationToken cancellation);
}
public interface ITunnelEngine : IAsyncDisposable
{
    event Action<TunnelState>? StateChanged;
    TunnelState State { get; }
    Task ConnectAsync(ServerProfile profile, UserSettings settings, CancellationToken cancellation);
    Task DisconnectAsync();
}
public sealed class NoxException(string safeMessage, string code = "") : Exception(safeMessage)
{
    public string Code { get; } = code;
}
