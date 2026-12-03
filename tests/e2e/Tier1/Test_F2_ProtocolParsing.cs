using System;
using System.Linq;
using VpnScanner.Tests.E2E.Fixtures;
using VpnScanner.Tests.E2E.TestFramework;
using VpnScanner.Core;

namespace VpnScanner.Tests.E2E.Tier1;

public sealed class Test_F2_ProtocolParsing
{
    [E2ETest("T1_F2_01", 1, "F2", "Parse VLESS URI with Reality, flow, and public key", "ORIGINAL_REQUEST §R1")]
    public void Test_ParseVlessReality()
    {
        var parsed = LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out var error);
        Assert.True(parsed, $"Failed to parse VLESS URI: {error}");
        Assert.NotNull(node, "Parsed node should not be null.");

        Assert.Equal("vless", node!.Protocol);
        Assert.Equal("198.51.100.1", node.Address);
        Assert.Equal(443, node.Port);
        Assert.Equal("a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d", node.Id);
        Assert.Equal("reality", node.Security);
        Assert.Equal("xtls-rprx-vision", node.Flow);
        Assert.Equal("speedtest.net", node.Sni);
        Assert.Equal("chrome", node.Fingerprint);
        Assert.Contains("Canonical-VLESS-Reality", node.Remark);
    }

    [E2ETest("T1_F2_02", 1, "F2", "Parse VMess Base64-encoded JSON configuration", "ORIGINAL_REQUEST §R1")]
    public void Test_ParseVmessBase64Json()
    {
        var parsed = LinkParser.TryParse(TestFixtures.ValidVmessBase64, out var node, out var error);
        Assert.True(parsed, $"Failed to parse VMess config: {error}");
        Assert.NotNull(node, "Parsed node should not be null.");

        Assert.Equal("vmess", node!.Protocol);
        Assert.Equal("198.51.100.3", node.Address);
        Assert.Equal(443, node.Port);
        Assert.Equal("c3d4def6-a7b8-9c0d-1e2f-3a4b5c6d7e8f", node.Id);
        Assert.Equal("ws", node.Network);
        Assert.Equal("/vmess", node.Path);
        Assert.Equal("tls", node.Security);
        Assert.Equal("Canonical-VMess-WS", node.Remark);
    }

    [E2ETest("T1_F2_03", 1, "F2", "Parse Trojan URI with password, host, port, and SNI", "ORIGINAL_REQUEST §R1")]
    public void Test_ParseTrojan()
    {
        var parsed = LinkParser.TryParse(TestFixtures.ValidTrojan, out var node, out var error);
        Assert.True(parsed, $"Failed to parse Trojan URI: {error}");
        Assert.NotNull(node, "Parsed node should not be null.");

        Assert.Equal("trojan", node!.Protocol);
        Assert.Equal("198.51.100.4", node.Address);
        Assert.Equal(443, node.Port);
        Assert.Equal("Password123!", node.Id);
        Assert.Equal("trojan.example.com", node.Sni);
        Assert.Equal("Canonical-Trojan", node.Remark);
    }

    [E2ETest("T1_F2_04", 1, "F2", "Parse Shadowsocks SIP002 Base64 URI", "ORIGINAL_REQUEST §R1")]
    public void Test_ParseShadowsocks()
    {
        var parsed = LinkParser.TryParse(TestFixtures.ValidShadowsocks, out var node, out var error);
        Assert.True(parsed, $"Failed to parse Shadowsocks URI: {error}");
        Assert.NotNull(node, "Parsed node should not be null.");

        Assert.True(node!.Protocol.Equals("ss", StringComparison.OrdinalIgnoreCase) || node.Protocol.Equals("shadowsocks", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("198.51.100.5", node.Address);
        Assert.Equal(8388, node.Port);
        Assert.Equal("aes-256-gcm", node.Encryption);
        Assert.Equal("SecretKey99", node.Id);
        Assert.Equal("Canonical-Shadowsocks", node.Remark);
    }

    [E2ETest("T1_F2_05", 1, "F2", "Deduplicate identical endpoints by server:port:user key", "PROJECT §F2")]
    public void Test_DeduplicationPreservesUniqueEndpoints()
    {
        // Two links with same server, port, and uuid, but different remarks
        var link1 = "vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@198.51.100.1:443?security=tls&sni=test.com#Remark1";
        var link2 = "vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@198.51.100.1:443?security=tls&sni=test.com#Remark2";
        var link3 = "vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@198.51.100.2:443?security=tls&sni=test.com#Remark3";

        var payload = $"{link1}\n{link2}\n{link3}";
        var nodes = LinkParser.ExtractAndParse(payload, out var invalidCount);

        Assert.Equal(2, nodes.Count, "Duplicate endpoint should be deduplicated (expecting 2 unique nodes).");
        Assert.Equal(0, invalidCount);
        Assert.True(nodes.Any(n => n.Address == "198.51.100.1"));
        Assert.True(nodes.Any(n => n.Address == "198.51.100.2"));
    }
}
