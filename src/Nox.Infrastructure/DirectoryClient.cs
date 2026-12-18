using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Nox.Domain;

namespace Nox.Infrastructure;

public sealed class DirectoryClient : IDirectoryClient, IDisposable
{
    private readonly HttpClient http;
    public DirectoryClient(HttpMessageHandler? handler = null)
    {
        http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(15) };
    }
    public static Uri Endpoint(string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath != "/")
            throw new NoxException("Укажите HTTPS-адрес API без пути, логина и параметров.");
        return uri;
    }
    public async Task<DirectorySession> OpenAsync(string endpoint, string nickname, CancellationToken cancellation)
    {
        var root = Endpoint(endpoint);
        nickname = nickname.Trim().ToLowerInvariant();
        if (!System.Text.RegularExpressions.Regex.IsMatch(nickname, @"^[a-z0-9_][a-z0-9_.-]{2,31}$"))
            throw new NoxException("Никнейм: 3–32 символа, латиница, цифры, точка, дефис или _.");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "v1/profile/open"))
        { Content = JsonContent.Create(new { nickname }) };
        using var json = await SendAsync(request, cancellation).ConfigureAwait(false);
        var r = json.RootElement;
        var token = r.GetProperty("session_token").GetString() ?? "";
        if (token.Length is < 16 or > 512) throw new NoxException("API вернул некорректный сеанс.");
        return Build(root.ToString(), token, r.GetProperty("expires_at").GetInt64(), r);
    }
    public async Task<DirectorySession> RefreshAsync(DirectorySession session, CancellationToken cancellation)
    {
        using var request = Authorized(session, HttpMethod.Get, "v1/me/servers");
        using var json = await SendAsync(request, cancellation).ConfigureAwait(false);
        return Build(session.Endpoint, session.Token, session.ExpiresAt, json.RootElement);
    }
    public async Task LogoutAsync(DirectorySession session, CancellationToken cancellation)
    {
        using var request = Authorized(session, HttpMethod.Delete, "v1/profile/session");
        using var json = await SendAsync(request, cancellation).ConfigureAwait(false);
    }
    private static HttpRequestMessage Authorized(DirectorySession session, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(Endpoint(session.Endpoint), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        return request;
    }
    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new NoxException("Сеанс завершён. Откройте профиль заново.", "SESSION_EXPIRED");
            if (response.StatusCode == HttpStatusCode.NotFound) throw new NoxException("Профиль не найден или отключён.");
            if ((int)response.StatusCode == 429) throw new NoxException("Слишком много запросов. Подождите минуту.");
            if (!response.IsSuccessStatusCode) throw new NoxException("API не выполнил запрос.");
            if (response.StatusCode == HttpStatusCode.NoContent) return JsonDocument.Parse("{}");
            if (response.Content.Headers.ContentLength > 4_194_304) throw new NoxException("Ответ API слишком большой.");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(bytes, cancellation)) > 0)
            {
                if (buffer.Length + count > 4_194_304) throw new NoxException("Ответ API слишком большой.");
                buffer.Write(bytes, 0, count);
            }
            return JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (NoxException) { throw; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch { throw new NoxException("Нет соединения с API или ответ имеет неверный формат."); }
    }
    private static DirectorySession Build(string endpoint, string token, long expires, JsonElement root)
    {
        try
        {
            var profile = root.GetProperty("profile");
            var servers = root.GetProperty("servers");
            if (servers.GetArrayLength() > 50) throw new FormatException();
            var result = servers.EnumerateArray().Select(s => new ServerProfile(
                Text(s, "id", 100), Text(s, "name", 64), Text(s, "country_code", 2),
                Text(s, "location", 64), Text(s, "config", 65_536))).ToArray();
            if (result.Select(s => s.Id).Distinct().Count() != result.Length) throw new FormatException();
            return new(endpoint, Text(profile, "nickname", 32), Text(profile, "display_name", 64), token, expires, result);
        }
        catch { throw new NoxException("API вернул некорректный список серверов."); }
    }
    private static string Text(JsonElement element, string key, int limit)
    {
        var text = element.GetProperty(key).GetString() ?? "";
        if (text.Length > limit) throw new FormatException();
        return text;
    }
    public void Dispose() => http.Dispose();
}
