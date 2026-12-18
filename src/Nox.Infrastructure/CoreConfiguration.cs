using System.Text.Json;
using System.Text.Json.Nodes;
using Nox.Domain;

namespace Nox.Infrastructure;

public static class CoreConfiguration
{
    private static JsonObject Obj(params (string, object?)[] fields)
    {
        var result = new JsonObject();
        foreach (var (key, value) in fields) result[key] = JsonSerializer.SerializeToNode(value);
        return result;
    }
    private static JsonArray Arr(params JsonNode[] nodes) => new(nodes);
    public static string Xray(ProxyLink p, string address, int socksPort, string user, string password)
    {
        var endpoint = Obj(("address", address), ("port", p.Port));
        JsonObject settings;
        if (p.Protocol == "vless")
        {
            var client = Obj(("id", p.Credential), ("encryption", p.Option("encryption", "none")));
            if (p.Option("flow") is { Length: > 0 } flow) client["flow"] = flow;
            endpoint["users"] = Arr(client);
            settings = Obj(("vnext", Arr(endpoint)));
        }
        else
        {
            endpoint["password"] = p.Credential;
            if (p.Protocol == "ss") endpoint["method"] = p.Method;
            settings = Obj(("servers", Arr(endpoint)));
        }
        var outbound = Obj(("tag", "proxy"), ("protocol", p.Protocol == "ss" ? "shadowsocks" : p.Protocol), ("settings", settings));
        if (p.Protocol != "ss")
        {
            var stream = Obj(("network", p.Transport), ("security", p.Security));
            if (p.Security != "none")
            {
                var tls = Obj(("serverName", p.ServerName));
                if (p.Security == "reality")
                {
                    tls["fingerprint"] = p.Option("fp", "chrome");
                    tls["publicKey"] = p.Option("pbk");
                    tls["shortId"] = p.Option("sid");
                    if (p.Option("spx") is { Length: > 0 } spx) tls["spiderX"] = spx;
                    if (p.Option("pqv") is { Length: > 0 } pqv) tls["mldsa65Verify"] = pqv;
                }
                else
                {
                    tls["allowInsecure"] = false;
                    if (p.Option("fp") is { Length: > 0 } fp) tls["fingerprint"] = fp;
                    if (p.Option("alpn") is { Length: > 0 } alpn) tls["alpn"] = JsonSerializer.SerializeToNode(alpn.Split(','));
                }
                stream[p.Security + "Settings"] = tls;
            }
            if (p.Transport is "ws" or "httpupgrade" or "xhttp")
            {
                var transport = Obj(("path", p.Option("path", "/")));
                if (p.Option("host") is { Length: > 0 } host)
                {
                    transport["host"] = host;
                }
                if (p.Transport == "xhttp")
                {
                    transport["mode"] = p.Option("mode", "auto");
                    if (p.Option("extra") is { Length: > 0 } extra) transport["extra"] = JsonNode.Parse(extra);
                }
                stream[p.Transport + "Settings"] = transport;
            }
            if (p.Transport == "grpc") stream["grpcSettings"] = Obj(("serviceName", p.Option("serviceName")),
                ("authority", p.Option("authority", p.Option("host"))), ("multiMode", p.Option("mode") == "multi"));
            if (p.Transport is "tcp" or "raw" && p.Option("headerType") == "http")
                stream[p.Transport + "Settings"] = Obj(("header", Obj(("type", "http"),
                    ("request", Obj(("path", new[] { p.Option("path", "/") }),
                        ("headers", Obj(("Host", p.Option("host", p.Host).Split(',')))))))));
            outbound["streamSettings"] = stream;
        }
        return Obj(("log", Obj(("loglevel", "none"), ("access", "none"))),
            ("inbounds", Arr(Obj(("tag", "nox-socks"), ("listen", "127.0.0.1"), ("port", socksPort),
                ("protocol", "socks"), ("settings", Obj(("auth", "password"), ("udp", true),
                    ("accounts", Arr(Obj(("user", user), ("pass", password))))))))),
            ("outbounds", Arr(outbound))).ToJsonString();
    }

    public static string Tun(ProxyLink p, string address, UserSettings settings,
        int? socksPort = null, string user = "", string password = "")
    {
        JsonObject proxy;
        if (socksPort.HasValue)
            proxy = Obj(("type", "socks"), ("tag", "proxy"), ("server", "127.0.0.1"),
                ("server_port", socksPort.Value), ("version", "5"), ("username", user), ("password", password));
        else
        {
            if (!p.SupportsFallback) throw new NoxException("Этот транспорт доступен только через Xray.");
            proxy = Obj(("type", p.Protocol == "ss" ? "shadowsocks" : p.Protocol), ("tag", "proxy"),
                ("server", address), ("server_port", p.Port));
            if (p.Protocol == "vless")
            {
                proxy["uuid"] = p.Credential;
                if (p.Option("flow") is { Length: > 0 } flow) proxy["flow"] = flow;
            }
            else proxy["password"] = p.Credential;
            if (p.Protocol == "ss") proxy["method"] = p.Method;
            if (p.Protocol != "ss" && p.Security != "none")
            {
                var tls = Obj(("enabled", true), ("server_name", p.ServerName), ("insecure", false));
                if (p.Security == "reality")
                    tls["reality"] = Obj(("enabled", true), ("public_key", p.Option("pbk")), ("short_id", p.Option("sid")));
                tls["utls"] = Obj(("enabled", true), ("fingerprint", p.Option("fp", "chrome")));
                if (p.Option("alpn") is { Length: > 0 } alpn) tls["alpn"] = JsonSerializer.SerializeToNode(alpn.Split(','));
                proxy["tls"] = tls;
            }
            if (p.Transport is "ws" or "httpupgrade" or "grpc")
            {
                var transport = Obj(("type", p.Transport));
                if (p.Transport == "grpc") transport["service_name"] = p.Option("serviceName");
                else
                {
                    transport["path"] = p.Option("path", "/");
                    if (p.Option("host") is { Length: > 0 } host)
                    {
                        if (p.Transport == "ws") transport["headers"] = Obj(("Host", host));
                        else transport["host"] = host;
                    }
                }
                proxy["transport"] = transport;
            }
        }
        var tun = Obj(("type", "tun"), ("tag", "nox-tun"), ("interface_name", "NOX-TUN"),
            ("address", new[] { "172.29.231.1/30", "fdfe:dcba:9876::1/126" }), ("mtu", settings.Mtu),
            ("auto_route", true), ("strict_route", true), ("dns_mode", "hijack"),
            ("route_exclude_address", new[] { address + (address.Contains(':') ? "/128" : "/32") }));
        return Obj(
            ("log", Obj(("disabled", true))),
            ("dns", Obj(("servers", Arr(Obj(("type", "tcp"), ("tag", "remote"), ("server", settings.Dns),
                ("server_port", 53), ("detour", "proxy")))), ("final", "remote"), ("strategy", "ipv4_only"))),
            ("inbounds", Arr(tun)),
            ("outbounds", Arr(proxy, Obj(("type", "direct"), ("tag", "direct")))),
            ("route", Obj(("auto_detect_interface", true), ("find_process", true), ("default_domain_resolver", "remote"),
                ("rules", RouteRules(settings, true)),
                ("final", "proxy")))).ToJsonString();
    }

    public static string HiddifyTun(string parsed, ProxyLink link, string address, UserSettings settings)
    {
        if (!link.SupportsHiddify) throw new NoxException("Эти параметры требуют Xray.");
        // Only a single outbound from Hiddify's share-link parser is accepted. Never execute
        // imported inbounds, route rules, API listeners, scripts or subscription overrides.
        var source = JsonNode.Parse(parsed, documentOptions: new() { MaxDepth = 32 }) as JsonObject
            ?? throw new NoxException("Hiddify вернул некорректную конфигурацию.");
        if (source["outbounds"] is not JsonArray { Count: 1 } outbounds ||
            outbounds[0] is not JsonObject outbound ||
            outbound["type"]?.GetValue<string>() != (link.Protocol == "ss" ? "shadowsocks" : link.Protocol))
            throw new NoxException("Hiddify не распознал единственный сервер.");
        var proxy = (JsonObject)outbound.DeepClone();
        if (link.Protocol == "vless" && (proxy["encryption"]?.GetValue<string>() ?? "none") != link.Option("encryption", "none"))
            throw new NoxException("Hiddify не сохранил параметры VLESS Encryption.");
        if ((proxy["flow"]?.GetValue<string>() ?? "") != link.Option("flow"))
            throw new NoxException("Hiddify не сохранил VLESS flow.");
        if (proxy["detour"] is not null) throw new NoxException("Цепочки прокси пока не поддерживаются.");
        proxy["tag"] = "proxy";
        proxy["server"] = address;
        if (proxy["tls"] is JsonObject tls && tls["enabled"]?.GetValue<bool>() == true)
        {
            if (tls["insecure"]?.GetValue<bool>() == true)
                throw new NoxException("Небезопасный TLS отключён.");
            tls["server_name"] = link.ServerName;
        }
        var config = JsonNode.Parse(Tun(link, address, settings, 1, "unused", "unused"))!.AsObject();
        config["outbounds"] = Arr(proxy, Obj(("type", "direct"), ("tag", "direct")));
        // Hiddify owns all proxy sockets; auto_detect_interface protects its upstream dials.
        config["route"]!["rules"] = RouteRules(settings, false);
        return config.ToJsonString();
    }

    private static JsonArray RouteRules(UserSettings settings, bool xray)
    {
        var rules = new JsonArray();
        var excluded = SplitTunnel.Normalize(settings.ExcludedApps);
        if (excluded.Length > 0)
            rules.Add(Obj(("process_path", excluded), ("action", "route"), ("outbound", "direct")));
        rules.Add(Obj(("port", 53), ("action", "hijack-dns")));
        if (xray)
            rules.Add(Obj(("process_name", new[] { "xray.exe" }), ("action", "route"), ("outbound", "direct")));
        return rules;
    }

    public static string XrayHttp(ProxyLink link, string address, int port)
    {
        var config = JsonNode.Parse(Xray(link, address, port, "unused", "unused"))!.AsObject();
        config["inbounds"] = Arr(Obj(("tag", "nox-http"), ("listen", "127.0.0.1"), ("port", port),
            ("protocol", "http"), ("settings", new JsonObject())));
        return config.ToJsonString();
    }

    public static string SystemProxy(string generatedTunConfig, int port)
    {
        if (port is < 1 or > 65535) throw new NoxException("Некорректный порт локального прокси.");
        var config = JsonNode.Parse(generatedTunConfig)!.AsObject();
        // Generated NOX config only. Never pass an imported arbitrary JSON to this method.
        config["inbounds"] = Arr(Obj(("type", "mixed"), ("tag", "nox-local"),
            ("listen", "127.0.0.1"), ("listen_port", port)));
        config["route"]!["rules"] = new JsonArray();
        return config.ToJsonString();
    }
}
