using Nox.Domain;

namespace Nox.Desktop.Presentation;

public sealed class ServerRow(ServerProfile profile) : ObservableObject
{
    public ServerProfile Profile { get; } = profile;
    public string Name => Profile.Name;
    public string Country => string.IsNullOrWhiteSpace(Profile.CountryCode) ? "—" : Profile.CountryCode;
    public string Detail => string.Join(" / ", new[] { Profile.Location, Protocol }.Where(s => s.Length > 0));
    public string SearchText { get; } = $"{profile.Name} {profile.Location} {profile.CountryCode} {ProtocolName(profile.Config)}";
    public string Protocol
    {
        get
        {
            return ProtocolName(Profile.Config);
        }
    }
    private static string ProtocolName(string config)
    {
        var value = config.TrimStart();
        if (value.StartsWith('{')) return "JSON";
        var index = value.IndexOf(':');
        return index is > 0 and < 16 ? value[..index].ToUpperInvariant() : "КОНФИГ";
    }
    public bool CanRemove => Profile.Source == ProfileSource.Clipboard;
    public string Source => Profile.Source == ProfileSource.Api ? "API" : "ЛОКАЛЬНО";
    private bool selected;
    public bool Selected { get => selected; set => Set(ref selected, value); }
    private bool pending;
    public bool Pending { get => pending; set => Set(ref pending, value); }
    public override string ToString() => Name;
}
