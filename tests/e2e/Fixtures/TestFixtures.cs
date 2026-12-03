using System;

namespace VpnScanner.Tests.E2E.Fixtures;

public static class TestFixtures
{
    // Canonical VLESS reality link
    public const string ValidVlessReality =
        "vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@198.51.100.1:443?security=reality&encryption=none&pbk=abcdef1234567890abcdef1234567890abcdef12345&headerType=none&type=tcp&flow=xtls-rprx-vision&sni=speedtest.net&fp=chrome#Canonical-VLESS-Reality";

    // Canonical VLESS gRPC link
    public const string ValidVlessGrpc =
        "vless://b2c3d4e5-f6a7-8b9c-0d1e-2f3a4b5c6d7e@198.51.100.2:8443?security=tls&encryption=none&type=grpc&serviceName=vless-grpc&sni=grpc.example.com&fp=chrome#Canonical-VLESS-gRPC";

    // Canonical VMess base64 JSON link
    // {"add":"198.51.100.3","port":443,"id":"c3d4e5f6-a7b8-9c0d-1e2f-3a4b5c6d7e8f","aid":0,"net":"ws","path":"/vmess","tls":"tls","sni":"vmess.example.com","ps":"Canonical-VMess-WS"}
    public const string ValidVmessBase64 =
        "vmess://eyJhZGQiOiIxOTguNTEuMTAwLjMiLCJwb3J0Ijo0NDMsImlkIjoiYzNkNGRlZjYtYTdiOC05YzBkLTFlMmYtM2E0YjVjNmQ3ZThmIiwiYWlkIjowLCJuZXQiOiJ3cyIsInBhdGgiOiIvdm1lc3MiLCJ0bHMiOiJ0bHMiLCJzbmkiOiJ2bWVzcy5leGFtcGxlLmNvbSIsInBzIjoiQ2Fub25pY2FsLVZNZXNzLVdTIn0=";

    // Canonical Trojan link
    public const string ValidTrojan =
        "trojan://Password123!@198.51.100.4:443?security=tls&type=tcp&sni=trojan.example.com#Canonical-Trojan";

    // Canonical Shadowsocks link (SIP002 format)
    // base64("aes-256-gcm:SecretKey99") = "YWVzLTI1Ni1nY206U2VjcmV0S2V5OTk="
    public const string ValidShadowsocks =
        "ss://YWVzLTI1Ni1nY206U2VjcmV0S2V5OTk=@198.51.100.5:8388#Canonical-Shadowsocks";

    // Sample Barry-Far comment headers
    public const string BarryFarHeader1 = "#profile-title: base64:8J+GkyBHaXQ6YmFycnktZmFyIHwgU3ViMSDwn5Sl";
    public const string BarryFarHeader2 = "#profile-update-interval: 1";
    public const string BarryFarHeader3 = "#subscription-userinfo: upload=29; download=12; total=10737418240000000; expire=2546249531";
    public const string BarryFarHeader4 = "#support-url: https://github.com/barry-far/V2ray-config";

    // Malformed variants
    public const string MalformedVlessInvalidGuid =
        "vless://not-a-valid-guid@198.51.100.1:443?security=reality#InvalidGuid";

    public const string MalformedPortZero =
        "vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@198.51.100.1:0?security=reality#PortZero";

    public const string MalformedPortTooLarge =
        "vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@198.51.100.1:70000?security=reality#PortTooLarge";

    public const string MalformedBase64Padding =
        "vmess://invalid!!!base64===padding";

    public const string MalformedMissingHost =
        "vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@:443?security=reality#MissingHost";

    public const string UnknownProtocolScheme =
        "unknownprotocol://user:pass@198.51.100.1:443#UnknownScheme";

    public static VpnScanner.Core.ProxyNode CreateTestNode(string protocol = "vless", string address = "127.0.0.1", int port = 443, string id = "test-id", string remark = "test") =>
        new VpnScanner.Core.ProxyNode
        {
            Protocol = protocol,
            Address = address,
            Port = port,
            Id = id,
            RawUri = $"{protocol}://{id}@{address}:{port}#{remark}",
            DedupKey = $"{address}:{port}:{id}",
            Remark = remark
        };
}
