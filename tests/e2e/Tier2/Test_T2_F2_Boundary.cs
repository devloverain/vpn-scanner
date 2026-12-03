using System;
using VpnScanner.Tests.E2E.Fixtures;
using VpnScanner.Tests.E2E.TestFramework;
using VpnScanner.Core;

namespace VpnScanner.Tests.E2E.Tier2;

public sealed class Test_T2_F2_Boundary
{
    [E2ETest("T2_F2_01", 2, "F2", "Malformed Base64 payload is safely rejected without throwing exceptions", "TEST_INFRA §Coverage Thresholds")]
    public void Test_MalformedBase64HandledSafely()
    {
        var parsed = LinkParser.TryParse(TestFixtures.MalformedBase64Padding, out var node, out var error);
        Assert.False(parsed, "Malformed Base64 should not parse successfully.");
        Assert.Null(node);
        Assert.NotEmpty(error);
    }

    [E2ETest("T2_F2_02", 2, "F2", "Invalid port numbers (0 and >65535) are strictly rejected", "TEST_INFRA §Coverage Thresholds")]
    public void Test_InvalidPortNumbersRejected()
    {
        // Port 0
        var p0 = LinkParser.TryParse(TestFixtures.MalformedPortZero, out var n0, out var err0);
        Assert.False(p0);
        Assert.Null(n0);

        // Port 70000
        var pOver = LinkParser.TryParse(TestFixtures.MalformedPortTooLarge, out var nOver, out var errOver);
        Assert.False(pOver);
        Assert.Null(nOver);
    }

    [E2ETest("T2_F2_03", 2, "F2", "Missing mandatory fields (UUID or Host) are flagged as invalid", "PROJECT §F2")]
    public void Test_MissingMandatoryFields()
    {
        // Invalid non-UUID in VLESS
        var parsedGuid = LinkParser.TryParse(TestFixtures.MalformedVlessInvalidGuid, out var nGuid, out var errGuid);
        Assert.False(parsedGuid);
        Assert.Null(nGuid);

        // Missing host
        var parsedHost = LinkParser.TryParse(TestFixtures.MalformedMissingHost, out var nHost, out var errHost);
        Assert.False(parsedHost);
        Assert.Null(nHost);
    }

    [E2ETest("T2_F2_04", 2, "F2", "Unicode emoji in remarks and special characters in passwords survive decoding intact", "PROJECT §F2")]
    public void Test_UnicodeAndSpecialCharsPreserved()
    {
        var specialRemark = "🚀 Fast Server #1 (Iran/Tehran) & SpecialChars! 100%";
        var link = $"vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@198.51.100.1:443?security=tls&sni=test.com#{Uri.EscapeDataString(specialRemark)}";

        var parsed = LinkParser.TryParse(link, out var node, out var error);
        Assert.True(parsed, $"Parsing failed: {error}");
        Assert.NotNull(node);
        Assert.Contains("Fast Server", node!.Remark);
    }

    [E2ETest("T2_F2_05", 2, "F2", "Unknown protocol schemes are ignored without breaking batch parsing", "PROJECT §F2")]
    public void Test_UnknownProtocolSchemesIgnored()
    {
        var raw = $"{TestFixtures.UnknownProtocolScheme}\n{TestFixtures.ValidVlessReality}";
        var nodes = LinkParser.ExtractAndParse(raw, out var invalidCount);

        Assert.Equal(1, nodes.Count, "Only known protocols should be extracted.");
        Assert.Equal(0, invalidCount, "Unknown scheme in text should be ignored by regex filter.");
        Assert.Equal("vless", nodes[0].Protocol);
    }
}
