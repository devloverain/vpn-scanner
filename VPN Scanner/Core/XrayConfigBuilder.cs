using System.Text.Json;
using System.Text.Json.Serialization;

namespace VpnScanner.Core;

public static class XrayConfigBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = null
    };

    public static string Build(IReadOnlyList<BatchRoute> routes, bool httpProxy = false, bool activeRouting = false)
    {
        var inbounds = new List<object>(routes.Count);
        var outbounds = new List<object>(routes.Count + 2);
        var rules = new List<object>(routes.Count + (activeRouting ? 2 : 0));

        if (activeRouting)
        {
            // Reject QUIC (UDP/443) so browsers/YouTube immediately fall back to reliable TCP/HTTP2
            // instead of stalling on CDN/proxy servers that drop UDP.
            rules.Add(new Dictionary<string, object?>
            {
                ["type"] = "field",
                ["protocol"] = new[] { "quic" },
                ["outboundTag"] = "block"
            });
            rules.Add(new Dictionary<string, object?>
            {
                ["type"] = "field",
                ["network"] = "udp",
                ["port"] = "443",
                ["outboundTag"] = "block"
            });
        }

        foreach (var route in routes)
        {
            inbounds.Add(new Dictionary<string, object?>
            {
                ["tag"] = route.InboundTag,
                ["listen"] = "127.0.0.1",
                ["port"] = route.LocalPort,
                ["protocol"] = httpProxy ? "http" : "socks",
                ["settings"] = httpProxy ? null : new Dictionary<string, object?>
                {
                    ["auth"] = "noauth",
                    ["udp"] = true
                },
                ["sniffing"] = activeRouting
                    ? new Dictionary<string, object?>
                    {
                        ["enabled"] = true,
                        ["destOverride"] = new[] { "http", "tls", "quic" },
                        ["routeOnly"] = true
                    }
                    : new Dictionary<string, object?>
                    {
                        ["enabled"] = false
                    }
            });

            outbounds.Add(BuildOutbound(route.Result.Node, route.OutboundTag, activeRouting));
            rules.Add(new Dictionary<string, object?>
            {
                ["type"] = "field",
                ["inboundTag"] = new[] { route.InboundTag },
                ["outboundTag"] = route.OutboundTag
            });
        }

        outbounds.Add(new Dictionary<string, object?>
        {
            ["tag"] = "direct",
            ["protocol"] = "freedom"
        });
        outbounds.Add(new Dictionary<string, object?>
        {
            ["tag"] = "block",
            ["protocol"] = "blackhole"
        });

        var root = new Dictionary<string, object?>
        {
            ["log"] = new Dictionary<string, object?>
            {
                ["loglevel"] = "error"
            },
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
            ["routing"] = new Dictionary<string, object?>
            {
                ["domainStrategy"] = "AsIs",
                ["rules"] = rules
            }
        };

        return JsonSerializer.Serialize(root, JsonOptions);
    }

    private static Dictionary<string, object?> BuildOutbound(ProxyNode node, string tag, bool activeRouting)
    {
        var proto = node.Protocol.ToLowerInvariant();
        return proto switch
        {
            "vless" => BuildVlessOutbound(node, tag, activeRouting),
            "vmess" => BuildVmessOutbound(node, tag, activeRouting),
            "trojan" => BuildTrojanOutbound(node, tag, activeRouting),
            "shadowsocks" or "ss" => BuildShadowsocksOutbound(node, tag, activeRouting),
            _ => throw new NotSupportedException($"Protocol {node.Protocol} is not supported by the Xray configuration builder.")
        };
    }

    private static Dictionary<string, object?> BuildVlessOutbound(ProxyNode node, string tag, bool activeRouting)
    {
        var user = new Dictionary<string, object?>
        {
            ["id"] = node.Id,
            ["encryption"] = string.IsNullOrWhiteSpace(node.Encryption) ? "none" : node.Encryption
        };
        if (!string.IsNullOrWhiteSpace(node.Flow))
        {
            user["flow"] = node.Flow;
        }

        return new Dictionary<string, object?>
        {
            ["tag"] = tag,
            ["protocol"] = "vless",
            ["settings"] = new Dictionary<string, object?>
            {
                ["vnext"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["address"] = node.Address,
                        ["port"] = node.Port,
                        ["users"] = new object[] { user }
                    }
                }
            },
            ["streamSettings"] = BuildStreamSettings(node, activeRouting),
            ["mux"] = new Dictionary<string, object?>
            {
                ["enabled"] = false,
                ["concurrency"] = -1
            }
        };
    }

    private static Dictionary<string, object?> BuildVmessOutbound(ProxyNode node, string tag, bool activeRouting)
    {
        var user = new Dictionary<string, object?>
        {
            ["id"] = node.Id,
            ["alterId"] = node.AlterId,
            ["security"] = string.IsNullOrWhiteSpace(node.Encryption) ? "auto" : node.Encryption
        };

        return new Dictionary<string, object?>
        {
            ["tag"] = tag,
            ["protocol"] = "vmess",
            ["settings"] = new Dictionary<string, object?>
            {
                ["vnext"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["address"] = node.Address,
                        ["port"] = node.Port,
                        ["users"] = new object[] { user }
                    }
                }
            },
            ["streamSettings"] = BuildStreamSettings(node, activeRouting),
            ["mux"] = new Dictionary<string, object?>
            {
                ["enabled"] = false,
                ["concurrency"] = -1
            }
        };
    }

    private static Dictionary<string, object?> BuildTrojanOutbound(ProxyNode node, string tag, bool activeRouting)
    {
        var server = new Dictionary<string, object?>
        {
            ["address"] = node.Address,
            ["port"] = node.Port,
            ["password"] = node.Id
        };

        return new Dictionary<string, object?>
        {
            ["tag"] = tag,
            ["protocol"] = "trojan",
            ["settings"] = new Dictionary<string, object?>
            {
                ["servers"] = new object[] { server }
            },
            ["streamSettings"] = BuildStreamSettings(node, activeRouting),
            ["mux"] = new Dictionary<string, object?>
            {
                ["enabled"] = false,
                ["concurrency"] = -1
            }
        };
    }

    private static Dictionary<string, object?> BuildShadowsocksOutbound(ProxyNode node, string tag, bool activeRouting)
    {
        var server = new Dictionary<string, object?>
        {
            ["address"] = node.Address,
            ["port"] = node.Port,
            ["method"] = node.Encryption, // method (e.g. chacha20-ietf-poly1305, aes-256-gcm)
            ["password"] = node.Id
        };

        var outbound = new Dictionary<string, object?>
        {
            ["tag"] = tag,
            ["protocol"] = "shadowsocks",
            ["settings"] = new Dictionary<string, object?>
            {
                ["servers"] = new object[] { server }
            }
        };

        // Emit stream settings if Shadowsocks has plugins/transports or active routing keep-alive
        if (activeRouting || node.Network is "ws" or "grpc" or "httpupgrade" or "xhttp" || node.Security is "tls")
        {
            outbound["streamSettings"] = BuildStreamSettings(node, activeRouting);
        }

        return outbound;
    }

    private static Dictionary<string, object?> BuildStreamSettings(ProxyNode node, bool activeRouting)
    {
        var network = node.Network.Equals("raw", StringComparison.OrdinalIgnoreCase) ? "tcp" : node.Network;
        var stream = new Dictionary<string, object?>
        {
            ["network"] = network,
            ["security"] = node.Security is "tls" or "reality" ? node.Security : "none"
        };

        if (activeRouting)
        {
            // Prevent NAT idle timeouts (2-3 min drops) and lower interactive latency.
            stream["sockopt"] = new Dictionary<string, object?>
            {
                ["tcpKeepAliveIdle"] = 60,
                ["tcpKeepAliveInterval"] = 15,
                ["tcpNoDelay"] = true
            };
        }

        if (node.Security == "tls")
        {
            var tls = new Dictionary<string, object?>
            {
                ["allowInsecure"] = node.AllowInsecure,
                ["fingerprint"] = string.IsNullOrWhiteSpace(node.Fingerprint) ? "chrome" : node.Fingerprint
            };

            var serverName = FirstNonEmpty(node.Sni, node.Host);
            if (!string.IsNullOrWhiteSpace(serverName))
            {
                tls["serverName"] = serverName.Split(',')[0].Trim();
            }

            var alpn = SplitCsv(node.Alpn);
            if (alpn.Length > 0)
            {
                tls["alpn"] = alpn;
            }

            stream["tlsSettings"] = tls;
        }
        else if (node.Security == "reality")
        {
            stream["realitySettings"] = new Dictionary<string, object?>
            {
                ["show"] = false,
                ["fingerprint"] = string.IsNullOrWhiteSpace(node.Fingerprint) ? "chrome" : node.Fingerprint,
                ["serverName"] = node.Sni,
                ["publicKey"] = node.PublicKey,
                ["shortId"] = node.ShortId,
                ["spiderX"] = string.IsNullOrWhiteSpace(node.SpiderX) ? "/" : node.SpiderX
            };
        }

        switch (node.Network)
        {
            case "ws":
                var ws = new Dictionary<string, object?>
                {
                    ["path"] = string.IsNullOrWhiteSpace(node.Path) ? "/" : node.Path
                };
                if (!string.IsNullOrWhiteSpace(node.Host))
                {
                    ws["host"] = node.Host;
                }
                stream["wsSettings"] = ws;
                break;

            case "grpc":
                var grpc = new Dictionary<string, object?>
                {
                    ["serviceName"] = node.ServiceName,
                    ["multiMode"] = node.Mode.Equals("multi", StringComparison.OrdinalIgnoreCase)
                };
                if (activeRouting)
                {
                    grpc["idle_timeout"] = 60;
                    grpc["health_check_timeout"] = 20;
                    grpc["permit_without_stream"] = false;
                }
                if (!string.IsNullOrWhiteSpace(node.Authority))
                {
                    grpc["authority"] = node.Authority;
                }
                stream["grpcSettings"] = grpc;
                break;

            case "httpupgrade":
                var httpUpgrade = new Dictionary<string, object?>
                {
                    ["path"] = string.IsNullOrWhiteSpace(node.Path) ? "/" : node.Path
                };
                if (!string.IsNullOrWhiteSpace(node.Host))
                {
                    httpUpgrade["host"] = node.Host;
                }
                stream["httpupgradeSettings"] = httpUpgrade;
                break;

            case "xhttp":
                var xhttp = new Dictionary<string, object?>
                {
                    ["path"] = string.IsNullOrWhiteSpace(node.Path) ? "/" : node.Path
                };
                if (!string.IsNullOrWhiteSpace(node.Host))
                {
                    xhttp["host"] = node.Host;
                }
                if (!string.IsNullOrWhiteSpace(node.Mode))
                {
                    xhttp["mode"] = node.Mode;
                }
                stream["xhttpSettings"] = xhttp;
                break;

            default:
                if (node.HeaderType.Equals("http", StringComparison.OrdinalIgnoreCase))
                {
                    var hostValues = SplitCsv(node.Host);
                    var pathValues = SplitCsv(node.Path);
                    stream["rawSettings"] = new Dictionary<string, object?>
                    {
                        ["header"] = new Dictionary<string, object?>
                        {
                            ["type"] = "http",
                            ["request"] = new Dictionary<string, object?>
                            {
                                ["version"] = "1.1",
                                ["method"] = "GET",
                                ["path"] = pathValues.Length > 0 ? pathValues : new[] { "/" },
                                ["headers"] = new Dictionary<string, object?>
                                {
                                    ["Host"] = hostValues.Length > 0 ? hostValues : new[] { node.Address },
                                    ["User-Agent"] = new[] { "Mozilla/5.0" },
                                    ["Accept-Encoding"] = new[] { "gzip, deflate" },
                                    ["Connection"] = new[] { "keep-alive" }
                                }
                            }
                        }
                    };
                }
                break;
        }

        return stream;
    }

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static string[] SplitCsv(string value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
