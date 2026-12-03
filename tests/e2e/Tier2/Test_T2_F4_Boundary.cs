using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.Fixtures;
using VpnScanner.Tests.E2E.Mocks;
using VpnScanner.Tests.E2E.TestFramework;

namespace VpnScanner.Tests.E2E.Tier2;

public sealed class Test_T2_F4_Boundary
{
    [E2ETest("T2_F4_01", 2, "F4", "Offline Throne server returns graceful error without unhandled crash", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_OfflineThroneServerHandled()
    {
        // Point to an unused local port
        using var client = new ThroneBridgeClient("http://127.0.0.1:49999");

        var isAlive = await client.IsAliveAsync();
        Assert.False(isAlive, "Offline server should report not alive.");

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await client.SetModesAsync(true, false);
        });
    }

    [E2ETest("T2_F4_02", 2, "F4", "HTTP 400 Bad Request from Throne captured in ImportResult with error message", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_ThroneHttp400Handled()
    {
        using var mockThrone = new MockThroneServer();
        mockThrone.SimulateErrorOnImport = true;
        mockThrone.ErrorStatusCode = 400;

        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);
        var result = await client.ImportConfigsAsync(new[] { TestFixtures.ValidVlessReality });

        Assert.False(result.Success);
        Assert.NotNull(result.Error);
        Assert.Contains("400", result.Error!);
    }

    [E2ETest("T2_F4_03", 2, "F4", "Empty export payload rejected before network transmission", "PROJECT §F4")]
    public async Task Test_EmptyExportPayloadRejected()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await client.ImportConfigsAsync(Array.Empty<string>());
        });

        Assert.Equal(0, mockThrone.ReceivedImports.Count, "Zero network requests should be made for empty payload.");
    }

    [E2ETest("T2_F4_04", 2, "F4", "Unicode characters and quotes in remarks properly escaped in JSON handoff", "PROJECT §F4")]
    public async Task Test_UnicodeAndQuotesEscapedInJsonHandoff()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        var remarkWithSpecialChars = "vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@198.51.100.1:443?security=reality#Test\"Quote\" & <Tags> & \u0627\u06CC\u0631\u0627\u0646";
        var result = await client.ImportConfigsAsync(new[] { remarkWithSpecialChars });

        Assert.True(result.Success);
        Assert.Equal(1, mockThrone.ReceivedImports.Count);

        // Verify JSON parses cleanly
        using var doc = JsonDocument.Parse(mockThrone.ReceivedImports[0]);
        var text = doc.RootElement.GetProperty("text").GetString();
        Assert.Equal(remarkWithSpecialChars, text);
    }

    [E2ETest("T2_F4_05", 2, "F4", "Request cancellation token aborts import immediately", "PROJECT §F4")]
    public async Task Test_ImportRequestCancellation()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Pre-canceled

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await client.ImportConfigsAsync(new[] { TestFixtures.ValidVlessReality }, cts.Token);
        });
    }
}
