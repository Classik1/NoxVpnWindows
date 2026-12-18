using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nox.Domain;

namespace Nox.Infrastructure;

public sealed record DesktopRelease(Version Version, Uri Download, string Sha256, long Size);

public sealed class ReleaseUpdater : IDisposable
{
    public const string AssetName = "nox-windows-x64.zip";
    private const long MaxArchive = 768L * 1024 * 1024;
    private readonly HttpClient http;
    public ReleaseUpdater(HttpMessageHandler? handler = null)
    {
        http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NOX-VPN-Windows/" +
            typeof(ReleaseUpdater).Assembly.GetName().Version!.ToString(3));
    }

    public static bool IsNewer(string tag, Version installed, out Version version)
    {
        version = new Version(0, 0, 0);
        var value = tag.StartsWith("windows-v", StringComparison.Ordinal) ? tag[9..] : tag.TrimStart('v');
        return Regex.IsMatch(value, @"^\d+\.\d+\.\d+$") &&
            Version.TryParse(value, out version!) && version > new Version(installed.Major, installed.Minor, Math.Max(0, installed.Build));
    }

    public async Task<DesktopRelease?> CheckAsync(string repository, Version installed, CancellationToken cancellation)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (!Regex.IsMatch(repository, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$"))
            throw new NoxException("Укажите GitHub-репозиторий в формате owner/repo.");
        using var response = await GetAsync(new Uri($"https://api.github.com/repos/{repository}/releases?per_page=30"), false, cancellation);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        using var memory = new MemoryStream();
        await CopyLimitedAsync(stream, memory, 4 * 1024 * 1024, cancellation);
        using var document = JsonDocument.Parse(memory.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        var matches = new List<DesktopRelease>();
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean() ||
                !IsNewer(release.GetProperty("tag_name").GetString()!, installed, out var version)) continue;
            var assets = release.GetProperty("assets").EnumerateArray()
                .Where(a => a.GetProperty("name").GetString() == AssetName).ToArray();
            if (assets.Length != 1) continue;
            var asset = assets[0];
            var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
            if (digest is null || !Regex.IsMatch(digest, "^sha256:[a-fA-F0-9]{64}$")) continue;
            var url = asset.GetProperty("browser_download_url").GetString()!;
            if (!url.StartsWith($"https://github.com/{repository}/releases/download/", StringComparison.Ordinal)) continue;
            var size = asset.GetProperty("size").GetInt64();
            if (size is < 1 or > MaxArchive) continue;
            matches.Add(new(version, new Uri(url), digest[7..].ToLowerInvariant(), size));
        }
        return matches.OrderByDescending(r => r.Version).FirstOrDefault();
    }

    public async Task<string> StageAsync(DesktopRelease release, CancellationToken cancellation)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NOX VPN", "updates");
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(security);
        var archive = Path.Combine(directory, "release.zip");
        using (var response = await GetAsync(release.Download, true, cancellation))
        {
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(cancellation);
            await using var output = new FileStream(archive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await CopyLimitedAsync(input, output, Math.Min(release.Size, MaxArchive), cancellation);
            if (output.Length != release.Size) throw new NoxException("Архив обновления загружен не полностью.");
            output.Position = 0;
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(output, cancellation));
            if (hash != release.Sha256) throw new NoxException("SHA-256 обновления не совпадает. Установка отменена.");
        }
        var payload = Path.Combine(directory, "payload");
        await Task.Run(() => ExtractArchive(archive, payload, cancellation), cancellation);
        foreach (var file in new[] { "NoxVpn.exe", "NoxVpn.dll", "Nox.Infrastructure.dll", "Nox.Domain.dll",
            "NoxVpn.runtimeconfig.json", "native/xray.exe", "native/sing-box.exe", "native/HiddifyCore.exe",
            "native/wintun.dll", "native/hiddify-core.dll", "native/libcronet.dll" })
            if (!File.Exists(Path.Combine(payload, file))) throw new NoxException("В обновлении отсутствуют файлы приложения.");
        var assembly = System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(payload, "NoxVpn.dll"));
        if (assembly.Name != "NoxVpn" || assembly.Version is not { } incoming ||
            new Version(incoming.Major, incoming.Minor, incoming.Build) != release.Version)
            throw new NoxException("Версия приложения не совпадает с релизом.");
        File.Delete(archive);
        return payload;
    }

    public static string EntryPath(string root, string name)
    {
        var normalized = name.Replace('\\', '/');
        if (string.IsNullOrEmpty(normalized) || normalized.StartsWith('/') || normalized.Contains(':') ||
            normalized.Split('/').Any(s => s is ".." or "." || s.EndsWith(' ') || s.EndsWith('.') ||
                Regex.IsMatch(s, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase)))
            throw new NoxException("Небезопасный путь в архиве обновления.");
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var destination = Path.GetFullPath(Path.Combine(prefix, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new NoxException("Файл обновления находится вне каталога.");
        return destination;
    }

    public static void ExtractArchive(string archive, string destination, CancellationToken cancellation)
    {
        Directory.CreateDirectory(destination);
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 5000) throw new NoxException("Слишком много файлов в обновлении.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            var target = EntryPath(destination, entry.FullName);
            if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 || !paths.Add(target))
                throw new NoxException("Ссылки и повторяющиеся файлы в обновлении запрещены.");
            total = checked(total + entry.Length);
            if (total > 2L * 1024 * 1024 * 1024) throw new NoxException("Слишком большой архив обновления.");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            CopyLimitedAsync(input, output, entry.Length, cancellation).GetAwaiter().GetResult();
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, bool redirects, CancellationToken cancellation)
    {
        for (var i = 0; i < 6; i++)
        {
            if (url.Scheme != "https" || url.Port != 443 || url.UserInfo.Length != 0 ||
                url.Host is not ("api.github.com" or "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new NoxException("Недопустимый адрес обновления.");
            var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (!redirects || location is null) throw new NoxException("Недопустимое перенаправление.");
                url = location.IsAbsoluteUri ? location : new Uri(url, location);
            }
            else return response;
        }
        throw new NoxException("Слишком много перенаправлений.");
    }

    private static async Task CopyLimitedAsync(Stream input, Stream output, long limit, CancellationToken cancellation)
    {
        var buffer = new byte[65536];
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, cancellation)) > 0)
        {
            total += count;
            if (total > limit) throw new NoxException("Превышен размер ответа обновления.");
            await output.WriteAsync(buffer.AsMemory(0, count), cancellation);
        }
    }
    public void Dispose() => http.Dispose();
}
