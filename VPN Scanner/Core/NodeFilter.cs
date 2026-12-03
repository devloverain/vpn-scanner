using System;
using System.Collections.Generic;
using System.Linq;

namespace VpnScanner.Core;

public static class NodeFilter
{
    public static IReadOnlyList<ProxyNode> Apply(IReadOnlyList<ProxyNode> nodes, string filterText)
    {
        if (string.IsNullOrWhiteSpace(filterText))
        {
            return nodes;
        }

        var rules = ParseRules(filterText);
        if (rules.Count == 0)
        {
            return nodes;
        }

        var filtered = new List<ProxyNode>();
        foreach (var node in nodes)
        {
            if (MatchesAllRules(node, rules))
            {
                filtered.Add(node);
            }
        }

        return filtered;
    }

    private static List<FilterRule> ParseRules(string filterText)
    {
        var rules = new List<FilterRule>();
        var lines = filterText.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue; // skip empty lines and comments
            }

            var separatorIndex = trimmed.IndexOf('=');
            if (separatorIndex == -1)
            {
                separatorIndex = trimmed.IndexOf(':');
            }

            if (separatorIndex <= 0 || separatorIndex >= trimmed.Length - 1)
            {
                continue; // invalid format
            }

            var key = trimmed[..separatorIndex].Trim().ToLowerInvariant();
            var valPart = trimmed[(separatorIndex + 1)..].Trim();
            var values = valPart.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                .Select(v => v.Trim().ToLowerInvariant())
                                .ToList();

            if (values.Count > 0)
            {
                rules.Add(new FilterRule(key, values));
            }
        }

        return rules;
    }

    private static bool MatchesAllRules(ProxyNode node, List<FilterRule> rules)
    {
        foreach (var rule in rules)
        {
            if (!MatchesRule(node, rule))
            {
                return false;
            }
        }
        return true;
    }

    private static bool MatchesRule(ProxyNode node, FilterRule rule)
    {
        switch (rule.Key)
        {
            case "protocol":
            case "scheme":
                return rule.Values.Contains(node.Protocol.ToLowerInvariant()) ||
                       (node.Protocol.Equals("ss", StringComparison.OrdinalIgnoreCase) && rule.Values.Contains("shadowsocks")) ||
                       (node.Protocol.Equals("shadowsocks", StringComparison.OrdinalIgnoreCase) && rule.Values.Contains("ss")) ||
                       (node.Protocol.Equals("hy2", StringComparison.OrdinalIgnoreCase) && rule.Values.Contains("hysteria2")) ||
                       (node.Protocol.Equals("hysteria2", StringComparison.OrdinalIgnoreCase) && rule.Values.Contains("hy2"));

            case "type":
            case "network":
            case "net":
                return rule.Values.Any(val => 
                    node.Network.Equals(val, StringComparison.OrdinalIgnoreCase) ||
                    (val == "tcp" && node.Network.Equals("raw", StringComparison.OrdinalIgnoreCase)) ||
                    (val == "raw" && node.Network.Equals("tcp", StringComparison.OrdinalIgnoreCase)) ||
                    (val == "websocket" && node.Network.Equals("ws", StringComparison.OrdinalIgnoreCase)) ||
                    (val == "ws" && node.Network.Equals("websocket", StringComparison.OrdinalIgnoreCase)) ||
                    (val == "quic" && (node.Network.Equals("quic", StringComparison.OrdinalIgnoreCase) || node.Protocol.Equals("hysteria2", StringComparison.OrdinalIgnoreCase) || node.Protocol.Equals("hy2", StringComparison.OrdinalIgnoreCase)))
                );

            case "security":
                return rule.Values.Contains(node.Security.ToLowerInvariant());

            case "flow":
                return rule.Values.Contains(node.Flow.ToLowerInvariant());

            case "port":
                return rule.Values.Contains(node.Port.ToString());

            case "fp":
            case "fingerprint":
                return rule.Values.Contains(node.Fingerprint.ToLowerInvariant());

            case "sni":
                return rule.Values.Any(val => node.Sni.Contains(val, StringComparison.OrdinalIgnoreCase));

            case "host":
                return rule.Values.Any(val => node.Host.Contains(val, StringComparison.OrdinalIgnoreCase));

            case "path":
                return rule.Values.Any(val => node.Path.Contains(val, StringComparison.OrdinalIgnoreCase));

            case "servicename":
                return rule.Values.Any(val => node.ServiceName.Contains(val, StringComparison.OrdinalIgnoreCase));

            case "remark":
            case "name":
            case "ps":
                return rule.Values.Any(val => node.Remark.Contains(val, StringComparison.OrdinalIgnoreCase));

            case "address":
            case "ip":
                return rule.Values.Any(val => node.Address.Contains(val, StringComparison.OrdinalIgnoreCase));

            default:
                return true;
        }
    }

    private class FilterRule
    {
        public string Key { get; }
        public List<string> Values { get; }

        public FilterRule(string key, List<string> values)
        {
            Key = key;
            Values = values;
        }
    }
}
