using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VpnScanner.Core;

public static partial class LinkParser
{
    [GeneratedRegex(@"(vless|vmess|trojan|ss|shadowsocks|hysteria2|hy2)://[^\s\r\n]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ProtocolRegex();

    public static IReadOnlyList<ProxyNode> ExtractAndParse(string content, out int invalidCount)
    {
        return ExtractAndParseMulti([content], out invalidCount, out _);
    }

    public static IReadOnlyList<ProxyNode> ExtractAndParseMulti(
        IEnumerable<string> contents,
        out int invalidCount,
        out int duplicateCount)
    {
        invalidCount = 0;
        duplicateCount = 0;
        var nodes = new List<ProxyNode>();
        var dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var content in contents)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            var decoded = DecodeSubscription(content);
            var matches = ProtocolRegex().Matches(decoded);

            foreach (Match match in matches)
            {
                var raw = match.Value.Trim().Trim('"', '\'', ',', ';', ']', '}', '`');
                if (!TryParse(raw, out var node, out _))
                {
                    invalidCount++;
                    continue;
                }

                if (dedup.Add(node!.DedupKey))
                {
                    nodes.Add(node);
                }
                else
                {
                    duplicateCount++;
                }
            }
        }

        return nodes;
    }

    public static bool TryParse(string raw, out ProxyNode? node, out string error)
    {
        node = null;
        error = string.Empty;

        if (raw.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseVless(raw, out node, out error);
        }
        if (raw.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseVmess(raw, out node, out error);
        }
        if (raw.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseTrojan(raw, out node, out error);
        }
        if (raw.StartsWith("ss://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("shadowsocks://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseShadowsocks(raw, out node, out error);
        }
        if (raw.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseHysteria2(raw, out node, out error);
        }

        error = "Unsupported protocol scheme.";
        return false;
    }

    private static bool TryParseVless(string raw, out ProxyNode? node, out string error)
    {
        node = null;
        error = string.Empty;

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            error = "Invalid VLESS URI.";
            return false;
        }

        var id = Uri.UnescapeDataString(uri.UserInfo ?? string.Empty).Trim();
        if (!Guid.TryParse(id, out _))
        {
            error = "VLESS user ID is not a UUID.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port is <= 0 or > 65535)
        {
            error = "Host or port is invalid.";
            return false;
        }

        var query = ParseQuery(uri.Query);
        var network = Get(query, "type", "tcp").ToLowerInvariant();
        network = network switch
        {
            "tcp" => "raw",
            "raw" => "raw",
            "websocket" => "ws",
            _ => network
        };

        if (network is not ("raw" or "ws" or "grpc" or "httpupgrade" or "xhttp"))
        {
            error = $"Unsupported transport: {network}";
            return false;
        }

        var security = Get(query, "security", "none").ToLowerInvariant();
        if (security is not ("none" or "tls" or "reality"))
        {
            error = $"Unsupported security: {security}";
            return false;
        }

        if ((security == "tls" || security == "reality") && !query.ContainsKey("fp"))
        {
            var hashIndex = raw.IndexOf('#');
            var basePart = hashIndex >= 0 ? raw[..hashIndex] : raw;
            var fragmentPart = hashIndex >= 0 ? raw[hashIndex..] : string.Empty;
            var separator = basePart.Contains('?') ? "&" : "?";
            raw = $"{basePart}{separator}fp=chrome{fragmentPart}";
            query["fp"] = "chrome";
        }

        var sni = Get(query, "sni");
        var host = Get(query, "host");
        var path = Get(query, "path", "/");
        var serviceName = Get(query, "serviceName");
        var authority = Get(query, "authority");
        var mode = Get(query, "mode");

        if (network == "grpc" && string.IsNullOrWhiteSpace(serviceName))
        {
            serviceName = path.TrimStart('/');
        }

        if (security == "reality")
        {
            if (string.IsNullOrWhiteSpace(Get(query, "pbk")))
            {
                error = "Reality public key is missing.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(sni))
            {
                error = "Reality SNI is missing.";
                return false;
            }
        }

        var canonicalQuery = string.Join("&", query
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Value, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key.ToLowerInvariant()}={pair.Value}"));

        var dedupKey = $"vless:{id.ToLowerInvariant()}@{uri.IdnHost.ToLowerInvariant()}:{uri.Port}?{canonicalQuery}";
        var remark = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));

        node = new ProxyNode
        {
            Protocol = "vless",
            RawUri = raw,
            Address = uri.IdnHost,
            Port = uri.Port,
            Id = id,
            Encryption = Get(query, "encryption", "none"),
            Flow = Get(query, "flow"),
            Network = network,
            Security = security,
            Sni = sni,
            Fingerprint = Get(query, "fp", "chrome"),
            PublicKey = Get(query, "pbk"),
            ShortId = Get(query, "sid"),
            SpiderX = Get(query, "spx"),
            Host = host,
            Path = string.IsNullOrWhiteSpace(path) ? "/" : path,
            ServiceName = serviceName,
            Authority = authority,
            Mode = mode,
            Alpn = Get(query, "alpn"),
            HeaderType = Get(query, "headerType", "none"),
            AllowInsecure = GetBool(query, "allowInsecure") || GetBool(query, "insecure"),
            Remark = remark,
            DedupKey = dedupKey
        };

        return true;
    }

    private static bool TryParseVmess(string raw, out ProxyNode? node, out string error)
    {
        node = null;
        error = string.Empty;

        var base64Part = raw[8..]; // strip vmess://

        // Check if VMess URL is encoded JSON
        if (TryParseVmessJson(base64Part, raw, out node, out error))
        {
            return true;
        }

        // Fallback: Parse VMess as a standard URI (like VLESS)
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            var id = Uri.UnescapeDataString(uri.UserInfo ?? string.Empty).Trim();
            if (!Guid.TryParse(id, out _))
            {
                error = "VMess user ID is not a UUID.";
                return false;
            }

            var query = ParseQuery(uri.Query);
            var network = Get(query, "type", "tcp").ToLowerInvariant();
            network = network switch
            {
                "tcp" => "raw",
                "raw" => "raw",
                "websocket" => "ws",
                _ => network
            };

            var security = Get(query, "security", "none").ToLowerInvariant();
            if ((security == "tls" || security == "reality") && !query.ContainsKey("fp"))
            {
                var hashIndex = raw.IndexOf('#');
                var basePart = hashIndex >= 0 ? raw[..hashIndex] : raw;
                var fragmentPart = hashIndex >= 0 ? raw[hashIndex..] : string.Empty;
                var separator = basePart.Contains('?') ? "&" : "?";
                raw = $"{basePart}{separator}fp=chrome{fragmentPart}";
                query["fp"] = "chrome";
            }
            var aidStr = Get(query, "aid", "0");
            int.TryParse(aidStr, out var aid);

            var path = Get(query, "path", "/");
            var host = Get(query, "host");
            var sni = Get(query, "sni", host);

            var dedupKey = $"vmess:{id.ToLowerInvariant()}@{uri.IdnHost.ToLowerInvariant()}:{uri.Port}?net={network}&security={security}&path={path}&host={host.ToLowerInvariant()}&sni={sni.ToLowerInvariant()}&aid={aid}";
            var remark = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));

            node = new ProxyNode
            {
                Protocol = "vmess",
                RawUri = raw,
                Address = uri.IdnHost,
                Port = uri.Port,
                Id = id,
                AlterId = aid,
                Encryption = Get(query, "scy", "auto"),
                Network = network,
                Security = security,
                Sni = Get(query, "sni"),
                Host = Get(query, "host"),
                Path = Get(query, "path", "/"),
                ServiceName = Get(query, "serviceName"),
                Authority = Get(query, "authority"),
                Alpn = Get(query, "alpn"),
                Fingerprint = Get(query, "fp", "chrome"),
                AllowInsecure = GetBool(query, "allowInsecure") || GetBool(query, "insecure"),
                Remark = remark,
                DedupKey = dedupKey
            };
            return true;
        }

        return false;
    }

    private static bool TryParseVmessJson(string base64, string raw, out ProxyNode? node, out string error)
    {
        node = null;
        error = string.Empty;

        try
        {
            var padded = PadBase64(base64);
            var bytes = Convert.FromBase64String(padded);
            var json = Encoding.UTF8.GetString(bytes);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var add = GetJsonString(root, "add");
            var port = GetJsonInt(root, "port");
            var id = GetJsonString(root, "id");
            var aid = GetJsonInt(root, "aid");
            var scy = GetJsonString(root, "scy");
            if (string.IsNullOrWhiteSpace(scy)) scy = "auto";
            
            var net = GetJsonString(root, "net").ToLowerInvariant();
            net = net switch
            {
                "tcp" => "raw",
                "raw" => "raw",
                "websocket" => "ws",
                _ => net
            };

            var tls = GetJsonString(root, "tls").ToLowerInvariant();
            var security = tls is "tls" or "reality" ? tls : "none";

            var sni = GetJsonString(root, "sni");
            var host = GetJsonString(root, "host");
            var path = GetJsonString(root, "path");
            if (string.IsNullOrWhiteSpace(path)) path = "/";

            var alpn = GetJsonString(root, "alpn");
            var fp = GetJsonString(root, "fp");
            if (string.IsNullOrWhiteSpace(fp)) fp = "chrome";

            var ins = GetJsonString(root, "insecure");
            var allowInsecure = ins == "1" || ins.Equals("true", StringComparison.OrdinalIgnoreCase);
            var remark = GetJsonString(root, "ps");

            if (string.IsNullOrWhiteSpace(add) || port <= 0 || string.IsNullOrWhiteSpace(id))
            {
                error = "VMess JSON configuration is missing required fields.";
                return false;
            }

            var dedupKey = $"vmess:{id.ToLowerInvariant()}@{add.ToLowerInvariant()}:{port}?net={net}&security={security}&path={path}&host={host.ToLowerInvariant()}&sni={sni.ToLowerInvariant()}&aid={aid}";

            node = new ProxyNode
            {
                Protocol = "vmess",
                RawUri = raw,
                Address = add,
                Port = port,
                Id = id,
                AlterId = aid,
                Encryption = scy,
                Network = net,
                Security = security,
                Sni = sni,
                Host = host,
                Path = path,
                Alpn = alpn,
                Fingerprint = fp,
                AllowInsecure = allowInsecure,
                Remark = remark,
                DedupKey = dedupKey
            };
            return true;
        }
        catch (Exception ex)
        {
            error = $"VMess JSON parsing failed: {ex.Message}";
            return false;
        }
    }

    private static bool TryParseTrojan(string raw, out ProxyNode? node, out string error)
    {
        node = null;
        error = string.Empty;

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            error = "Invalid Trojan URI.";
            return false;
        }

        var password = Uri.UnescapeDataString(uri.UserInfo ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(password))
        {
            error = "Trojan password is empty.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port is <= 0 or > 65535)
        {
            error = "Host or port is invalid.";
            return false;
        }

        var query = ParseQuery(uri.Query);
        var network = Get(query, "type", "tcp").ToLowerInvariant();
        network = network switch
        {
            "tcp" => "raw",
            "raw" => "raw",
            "websocket" => "ws",
            _ => network
        };

        var security = Get(query, "security", "tls").ToLowerInvariant(); // Trojan defaults to tls

        if ((security == "tls" || security == "reality") && !query.ContainsKey("fp"))
        {
            var hashIndex = raw.IndexOf('#');
            var basePart = hashIndex >= 0 ? raw[..hashIndex] : raw;
            var fragmentPart = hashIndex >= 0 ? raw[hashIndex..] : string.Empty;
            var separator = basePart.Contains('?') ? "&" : "?";
            raw = $"{basePart}{separator}fp=chrome{fragmentPart}";
            query["fp"] = "chrome";
        }

        var canonicalQuery = string.Join("&", query
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Value, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key.ToLowerInvariant()}={pair.Value}"));

        var dedupKey = $"trojan:{password}@{uri.IdnHost.ToLowerInvariant()}:{uri.Port}?{canonicalQuery}";
        var remark = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));

        node = new ProxyNode
        {
            Protocol = "trojan",
            RawUri = raw,
            Address = uri.IdnHost,
            Port = uri.Port,
            Id = password,
            Encryption = "none",
            Network = network,
            Security = security,
            Sni = Get(query, "sni", Get(query, "peer")),
            Host = Get(query, "host"),
            Path = Get(query, "path", "/"),
            ServiceName = Get(query, "serviceName"),
            Authority = Get(query, "authority"),
            Alpn = Get(query, "alpn"),
            Fingerprint = Get(query, "fp", "chrome"),
            PublicKey = Get(query, "pbk"),
            ShortId = Get(query, "sid"),
            SpiderX = Get(query, "spx"),
            AllowInsecure = GetBool(query, "allowInsecure") || GetBool(query, "insecure"),
            Remark = remark,
            DedupKey = dedupKey
        };

        return true;
    }

    private static bool TryParseShadowsocks(string raw, out ProxyNode? node, out string error)
    {
        node = null;
        error = string.Empty;

        // strip ss://
        var rest = raw[5..];
        var remark = string.Empty;
        var hashIdx = rest.IndexOf('#');
        if (hashIdx >= 0)
        {
            remark = Uri.UnescapeDataString(rest[(hashIdx + 1)..]);
            rest = rest[..hashIdx];
        }

        string decoded;
        string address = string.Empty;
        int port = 0;
        string method = string.Empty;
        string password = string.Empty;
        string queryStr = string.Empty;

        // check if SIP002 format (contains @ in the unencoded part, or at least we have base64@host:port)
        var atIdx = rest.IndexOf('@');
        if (atIdx >= 0)
        {
            var base64Part = rest[..atIdx];
            var hostPortQuery = rest[(atIdx + 1)..];

            try
            {
                var base64DecodedBytes = Convert.FromBase64String(PadBase64(base64Part));
                decoded = Encoding.UTF8.GetString(base64DecodedBytes);
            }
            catch (Exception ex)
            {
                error = $"Invalid Shadowsocks base64 userinfo: {ex.Message}";
                return false;
            }

            var colonIdx = decoded.IndexOf(':');
            if (colonIdx < 0)
            {
                error = "Invalid Shadowsocks userinfo format (missing method:password).";
                return false;
            }
            method = decoded[..colonIdx].Trim();
            password = decoded[(colonIdx + 1)..].Trim();

            var qIdx = hostPortQuery.IndexOf('?');
            var hostPort = hostPortQuery;
            if (qIdx >= 0)
            {
                hostPort = hostPortQuery[..qIdx];
                queryStr = hostPortQuery[(qIdx + 1)..];
            }

            var hpColonIdx = hostPort.LastIndexOf(':');
            if (hpColonIdx < 0)
            {
                error = "Invalid Shadowsocks server address format (missing host:port).";
                return false;
            }
            address = hostPort[..hpColonIdx].Trim();
            var portStr = hostPort[(hpColonIdx + 1)..].Trim();
            if (!int.TryParse(portStr, out port) || port is <= 0 or > 65535)
            {
                error = $"Invalid port: {portStr}";
                return false;
            }
        }
        else
        {
            // Legacy: ss://base64(method:password@host:port)
            try
            {
                var base64DecodedBytes = Convert.FromBase64String(PadBase64(rest));
                decoded = Encoding.UTF8.GetString(base64DecodedBytes);
            }
            catch (Exception ex)
            {
                error = $"Invalid Shadowsocks legacy base64: {ex.Message}";
                return false;
            }

            var firstColon = decoded.IndexOf(':');
            var lastAt = decoded.LastIndexOf('@');
            var lastColon = decoded.LastIndexOf(':');

            if (firstColon < 0 || lastAt < 0 || lastColon < 0 || lastColon < lastAt)
            {
                error = "Invalid Shadowsocks legacy format.";
                return false;
            }

            method = decoded[..firstColon].Trim();
            password = decoded[(firstColon + 1)..lastAt].Trim();
            address = decoded[(lastAt + 1)..lastColon].Trim();
            var portStr = decoded[(lastColon + 1)..].Trim();
            if (!int.TryParse(portStr, out port) || port is <= 0 or > 65535)
            {
                error = $"Invalid port: {portStr}";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(method) || string.IsNullOrWhiteSpace(password))
        {
            error = "Shadowsocks address, method, or password is empty.";
            return false;
        }

        var query = ParseQuery(queryStr);
        var network = "raw";
        var path = "/";
        var host = string.Empty;
        var security = "none";

        if (query.TryGetValue("plugin", out var pluginVal))
        {
            var decodedPlugin = WebUtility.UrlDecode(pluginVal);
            if (decodedPlugin.Contains("v2ray-plugin", StringComparison.OrdinalIgnoreCase)
                || decodedPlugin.Contains("obfs-local", StringComparison.OrdinalIgnoreCase))
            {
                var pluginParts = decodedPlugin.Split(';', StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in pluginParts)
                {
                    var splitPart = part.Split('=', 2);
                    var k = splitPart[0].Trim().ToLowerInvariant();
                    var v = splitPart.Length > 1 ? splitPart[1].Trim() : string.Empty;

                    if (k == "mode" && v.Equals("websocket", StringComparison.OrdinalIgnoreCase))
                    {
                        network = "ws";
                    }
                    else if (k == "path")
                    {
                        path = v;
                    }
                    else if (k == "host" || k == "obfs-host")
                    {
                        host = v;
                    }
                    else if (k == "tls")
                    {
                        security = "tls";
                    }
                }
            }
        }

        var dedupKey = $"ss:{method.ToLowerInvariant()}:{password}@{address.ToLowerInvariant()}:{port}?net={network.ToLowerInvariant()}&security={security.ToLowerInvariant()}&host={host.ToLowerInvariant()}&path={path}";

        node = new ProxyNode
        {
            Protocol = "shadowsocks",
            RawUri = raw,
            Address = address,
            Port = port,
            Id = password,
            Encryption = method,
            Network = network,
            Security = security,
            Host = host,
            Path = path,
            Remark = remark,
            DedupKey = dedupKey
        };

        return true;
    }

    private static bool TryParseHysteria2(string raw, out ProxyNode? node, out string error)
    {
        node = null;
        error = string.Empty;

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            error = "Invalid Hysteria2 URI.";
            return false;
        }

        var auth = Uri.UnescapeDataString(uri.UserInfo ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(auth))
        {
            error = "Hysteria2 auth/password is empty.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "Host is missing.";
            return false;
        }

        var port = uri.Port > 0 ? uri.Port : 443;
        var query = ParseQuery(uri.Query);

        var sni = Get(query, "sni", uri.IdnHost);
        var insecure = GetBool(query, "insecure") || GetBool(query, "allowInsecure") || Get(query, "insecure") == "1";
        var obfs = Get(query, "obfs", "none");
        var alpn = Get(query, "alpn", "h3");
        var remark = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));

        var dedupKey = $"hy2:{auth}@{uri.IdnHost.ToLowerInvariant()}:{port}?sni={sni.ToLowerInvariant()}&obfs={obfs.ToLowerInvariant()}&insecure={(insecure ? 1 : 0)}";

        node = new ProxyNode
        {
            Protocol = "hysteria2",
            RawUri = raw,
            Address = uri.IdnHost,
            Port = port,
            Id = auth,
            Encryption = string.IsNullOrWhiteSpace(obfs) ? "none" : obfs,
            Network = "quic",
            Security = "tls",
            Sni = sni,
            Fingerprint = Get(query, "fp", "chrome"),
            AllowInsecure = insecure,
            Alpn = alpn,
            Remark = remark,
            DedupKey = dedupKey
        };

        return true;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var trimmed = query.TrimStart('?');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return result;
        }

        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = pair.Split('=', 2);
            var key = WebUtility.UrlDecode(split[0]).Trim();
            var value = split.Length > 1 ? WebUtility.UrlDecode(split[1]).Trim() : string.Empty;
            if (!string.IsNullOrWhiteSpace(key))
            {
                result[key] = value;
            }
        }

        return result;
    }

    private static string Get(IReadOnlyDictionary<string, string> query, string key, string fallback = "")
        => query.TryGetValue(key, out var value) ? value : fallback;

    private static bool GetBool(IReadOnlyDictionary<string, string> query, string key)
    {
        if (!query.TryGetValue(key, out var value))
        {
            return false;
        }

        return value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetJsonString(JsonElement element, string propName)
    {
        if (element.TryGetProperty(propName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString() ?? string.Empty;
            }
            if (prop.ValueKind == JsonValueKind.Number)
            {
                return prop.GetRawText();
            }
            if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return prop.GetBoolean().ToString();
            }
        }
        return string.Empty;
    }

    private static int GetJsonInt(JsonElement element, string propName)
    {
        if (element.TryGetProperty(propName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.Number)
            {
                if (prop.TryGetInt32(out var val))
                {
                    return val;
                }
            }
            if (prop.ValueKind == JsonValueKind.String)
            {
                var str = prop.GetString();
                if (int.TryParse(str, out var val))
                {
                    return val;
                }
            }
        }
        return 0;
    }

    private static string PadBase64(string base64)
    {
        var compact = new string(base64.Where(ch => !char.IsWhiteSpace(ch)).ToArray())
            .Replace('-', '+')
            .Replace('_', '/');

        var remainder = compact.Length % 4;
        if (remainder > 0)
        {
            compact = compact.PadRight(compact.Length + (4 - remainder), '=');
        }
        return compact;
    }

    public static string DecodeSubscription(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var lines = input.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        var payloadLines = new List<string>(lines.Length);

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            // Strip metadata headers (#profile-title, #subscription-userinfo, #support-url, comments)
            if (trimmed.StartsWith('#') || trimmed.StartsWith("//") || trimmed.StartsWith(';'))
            {
                continue;
            }

            payloadLines.Add(trimmed);
        }

        if (payloadLines.Count == 0)
        {
            return input;
        }

        var joined = string.Join("\n", payloadLines);

        // If the payload contains raw protocol links, return immediately
        if (ContainsProtocolScheme(joined))
        {
            return joined;
        }

        // Test if all payload lines together form a monolithic Base64 block
        var compact = PadBase64(string.Concat(payloadLines));
        try
        {
            var bytes = Convert.FromBase64String(compact);
            var decoded = Encoding.UTF8.GetString(bytes);
            if (ContainsProtocolScheme(decoded))
            {
                return decoded;
            }
        }
        catch
        {
            // Not a monolithic Base64 block
        }

        // Test if lines are individually Base64 encoded
        var individualDecoded = new StringBuilder();
        var foundAny = false;
        foreach (var line in payloadLines)
        {
            if (ContainsProtocolScheme(line))
            {
                individualDecoded.AppendLine(line);
                foundAny = true;
                continue;
            }

            try
            {
                var lineBytes = Convert.FromBase64String(PadBase64(line));
                var lineText = Encoding.UTF8.GetString(lineBytes);
                if (ContainsProtocolScheme(lineText))
                {
                    individualDecoded.AppendLine(lineText);
                    foundAny = true;
                }
            }
            catch
            {
                // Line is not Base64
            }
        }

        return foundAny ? individualDecoded.ToString() : input;
    }

    private static bool ContainsProtocolScheme(string text)
    {
        return text.Contains("vless://", StringComparison.OrdinalIgnoreCase)
            || text.Contains("vmess://", StringComparison.OrdinalIgnoreCase)
            || text.Contains("trojan://", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ss://", StringComparison.OrdinalIgnoreCase)
            || text.Contains("shadowsocks://", StringComparison.OrdinalIgnoreCase)
            || text.Contains("hy2://", StringComparison.OrdinalIgnoreCase)
            || text.Contains("hysteria2://", StringComparison.OrdinalIgnoreCase);
    }

    public static string DecodeSubscriptionIfNeeded(string input) => DecodeSubscription(input);
}
