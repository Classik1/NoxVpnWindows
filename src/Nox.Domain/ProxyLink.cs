using System.Text;
using System.Text.Json;

namespace Nox.Domain;

public sealed record ProxyLink(string Protocol, string Host, int Port, string Credential,
    string Method, IReadOnlyDictionary<string, string> Options, string Name)
{
    public string Option(string key, string fallback = "") => Options.GetValueOrDefault(key, fallback);
    public string Transport => Option("type", "tcp").ToLowerInvariant();
    public string Security => Option("security", Protocol == "trojan" ? "tls" : "none").ToLowerInvariant();
    public string ServerName => Option("sni", Host);
    public bool SupportsFallback => Transport is ("tcp" or "raw" or "ws" or "grpc" or "httpupgrade")
        && Option("encryption", "none") == "none" && Option("headerType", "none") == "none"
        && Option("mode") != "multi" && Option("pqv").Length == 0
        && (Transport != "grpc" || Option("authority", Option("host")).Length == 0);
    // Hiddify's share-link converter currently drops these Xray-specific gRPC/REALITY fields.
    public bool SupportsHiddify => Option("pqv").Length == 0 &&
        (Transport != "grpc" || Option("mode") != "multi" && Option("authority", Option("host")).Length == 0);
    public override string ToString() => $"{Protocol} / {Host}:{Port}"; // No user-info or query.

    public static ProxyLink Parse(string input)
    {
        try { return ParseCore(input.Trim().Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)); }
        catch (NoxException) { throw; }
        catch { throw new NoxException("Не удалось прочитать конфигурацию. Проверьте ссылку."); }
    }

    private static ProxyLink ParseCore(string text)
    {
        if (text.Length is 0 or > 65_536) throw new NoxException("Конфигурация пуста или слишком большая.");
        if (text.StartsWith('{')) throw new NoxException("Произвольный JSON пока не поддерживается ПК-клиентом. Используйте ссылку.");
        if (text.StartsWith("ss://", StringComparison.OrdinalIgnoreCase) && !text.Split('#')[0].Contains('@'))
        {
            var decoded = Decode(text[5..].Split('#')[0]);
            if (!decoded.Contains('@')) throw new NoxException("Некорректный ключ Shadowsocks.");
            return ParseCore("ss://" + decoded + (text.Contains('#') ? "#" + text.Split('#', 2)[1] : ""));
        }
        var uri = new Uri(text, UriKind.Absolute);
        var protocol = uri.Scheme.ToLowerInvariant();
        if (protocol is not ("vless" or "trojan" or "ss"))
            throw new NoxException("Поддерживаются ссылки VLESS, Trojan и Shadowsocks.");
        if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port is < 1 or > 65535 || uri.UserInfo.Length == 0)
            throw new NoxException("В конфигурации отсутствует адрес, порт или ключ.");
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            var key = Uri.UnescapeDataString(pair[0]);
            // Share links are not application/x-www-form-urlencoded. '+' may belong to a key.
            if (!options.TryAdd(key, pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : ""))
                throw new NoxException("Повторяющиеся параметры в конфигурации.");
        }
        var credential = Uri.UnescapeDataString(uri.UserInfo);
        var method = "";
        if (protocol == "ss")
        {
            if (!credential.Contains(':')) credential = Decode(credential);
            var split = credential.IndexOf(':');
            if (split <= 0 || split == credential.Length - 1) throw new NoxException("Некорректный ключ Shadowsocks.");
            method = credential[..split]; credential = credential[(split + 1)..];
            if (options.ContainsKey("plugin")) throw new NoxException("Плагины Shadowsocks пока не поддерживаются.");
        }
        if (protocol == "vless" && !Guid.TryParse(credential, out _))
            throw new NoxException("Некорректный UUID VLESS.");
        var result = new ProxyLink(protocol, uri.IdnHost.Trim('[', ']'), uri.Port, credential, method,
            options, Uri.UnescapeDataString(uri.Fragment.TrimStart('#')));
        if (result.Transport is not ("tcp" or "raw" or "ws" or "grpc" or "httpupgrade" or "xhttp"))
            throw new NoxException("Этот транспорт пока не поддерживается ПК-клиентом.");
        if (result.Security is not ("none" or "tls" or "reality"))
            throw new NoxException("Неизвестный тип защиты транспорта.");
        if (new[] { "allowInsecure", "insecure" }.Any(k => result.Option(k).Equals("true", StringComparison.OrdinalIgnoreCase) || result.Option(k) == "1"))
            throw new NoxException("Небезопасный TLS отключён. Исправьте сертификат сервера.");
        if (result.Security == "reality" && result.Option("pbk").Length == 0)
            throw new NoxException("Не указан публичный ключ Reality.");
        if (result.Option("extra") is { Length: > 0 } extra)
        {
            if (result.Transport != "xhttp") throw new NoxException("Параметр extra допустим только для XHTTP.");
            using var json = JsonDocument.Parse(extra, new JsonDocumentOptions { MaxDepth = 16 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new NoxException("XHTTP extra должен быть JSON-объектом.");
        }
        if (result.Option("headerType", "none") is not ("none" or "http"))
            throw new NoxException("Неизвестный тип заголовка транспорта.");
        return result;
    }

    private static string Decode(string text)
    {
        var value = text.Replace('-', '+').Replace('_', '/');
        return Encoding.UTF8.GetString(Convert.FromBase64String(value.PadRight((value.Length + 3) / 4 * 4, '=')));
    }
}
