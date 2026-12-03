using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.Fixtures;
using VpnScanner.Tests.E2E.Mocks;
using VpnScanner.Tests.E2E.TestFramework;

namespace VpnScanner.Tests.E2E.Tier1;

public sealed class Test_F4_ConfigHandoff
{
    [E2ETest("T1_F4_01", 1, "F4", "Verify Throne import payload structure conforms strictly to PROJECT.md contract", "PROJECT §F4")]
    public async Task Test_ImportPayloadConformsToContract()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        var links = new[] { TestFixtures.ValidVlessReality };
        await client.ImportConfigsAsync(links);

        Assert.Equal(1, mockThrone.ReceivedImports.Count);
        var rawBody = mockThrone.ReceivedImports[0];

        using var doc = JsonDocument.Parse(rawBody);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("as", out var asProp), "Must contain 'as' field.");
        Assert.Equal("profiles", asProp.GetString());

        Assert.True(root.TryGetProperty("text", out var textProp), "Must contain 'text' field.");
        Assert.Equal(TestFixtures.ValidVlessReality, textProp.GetString());

        Assert.True(root.TryGetProperty("wait", out var waitProp), "Must contain 'wait' field.");
        Assert.True(waitProp.GetBoolean());
    }

    [E2ETest("T1_F4_02", 1, "F4", "Successful import parses returned count and profile IDs", "PROJECT §F4")]
    public async Task Test_ImportParsesResponseIds()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        var links = new[] { TestFixtures.ValidVlessReality, TestFixtures.ValidTrojan };
        var result = await client.ImportConfigsAsync(links);

        Assert.True(result.Success);
        Assert.Equal(2, result.Count);
        Assert.Equal(2, result.Ids.Count);
        Assert.Equal(1, result.Ids[0]);
        Assert.Equal(2, result.Ids[1]);
    }

    [E2ETest("T1_F4_03", 1, "F4", "Handoff single selected best configuration to Throne", "ORIGINAL_REQUEST §R1")]
    public async Task Test_HandoffSingleConfig()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        var result = await client.ImportConfigsAsync(new[] { TestFixtures.ValidVmessBase64 });
        Assert.True(result.Success);
        Assert.Equal(1, result.Count);
        Assert.Equal(1, result.Ids[0]);
    }

    [E2ETest("T1_F4_04", 1, "F4", "Handoff batch of top N valid configurations in a single multi-line payload", "PROJECT §F4")]
    public async Task Test_HandoffBatchConfigs()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        var batch = new List<string>
        {
            TestFixtures.ValidVlessReality,
            TestFixtures.ValidVlessGrpc,
            TestFixtures.ValidVmessBase64,
            TestFixtures.ValidTrojan,
            TestFixtures.ValidShadowsocks
        };

        var result = await client.ImportConfigsAsync(batch);
        Assert.True(result.Success);
        Assert.Equal(5, result.Count);
        Assert.Equal(5, result.Ids.Count);
    }

    [E2ETest("T1_F4_05", 1, "F4", "Query Throne status endpoint to verify bridge availability", "PROJECT §Interface Contracts")]
    public async Task Test_ThroneStatusEndpoint()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        var isAlive = await client.IsAliveAsync();
        Assert.True(isAlive, "Throne bridge should report alive when server is running.");
    }
}
