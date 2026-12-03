using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.Mocks;
using VpnScanner.Tests.E2E.TestFramework;
using VpnScanner.Core;

namespace VpnScanner.Tests.E2E.Tier2;

public sealed class Test_T2_F1_Boundary
{
    [E2ETest("T2_F1_01", 2, "F1", "Empty subscription payload handled gracefully without exception", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_EmptySubscriptionResponse()
    {
        using var mockServer = new MockSubscriptionServer();
        mockServer.SimulateEmptyResponse = true;

        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_t2_f1_{Guid.NewGuid():N}");
        try
        {
            using var client = new BarryFarSubscriptionClient(null, tempCache);
            var src = new BarryFarSubscriptionSource(1, "Empty.txt", $"{mockServer.BaseUrl}/primary/empty", $"{mockServer.BaseUrl}/cdn/empty");

            var content = await client.FetchWithFallbackAsync(src, useCache: false);
            Assert.Equal("", content);

            var nodes = LinkParser.ExtractAndParse(content, out var invalidCount);
            Assert.Equal(0, nodes.Count);
            Assert.Equal(0, invalidCount);
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }

    [E2ETest("T2_F1_02", 2, "F1", "Dual network failure throws descriptive HttpRequestException", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_DualNetworkFailure()
    {
        using var mockServer = new MockSubscriptionServer();
        mockServer.SimulateDualFailure = true;

        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_t2_f1_{Guid.NewGuid():N}");
        try
        {
            using var client = new BarryFarSubscriptionClient(null, tempCache);
            var src = new BarryFarSubscriptionSource(1, "Fail.txt", $"{mockServer.BaseUrl}/primary/fail", $"{mockServer.BaseUrl}/cdn/fail");

            await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                await client.FetchWithFallbackAsync(src, useCache: false);
            });
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }

    [E2ETest("T2_F1_03", 2, "F1", "Massive subscription payload (10,000+ nodes) parses without memory exhaustion", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_MassiveSubscriptionPayload()
    {
        using var mockServer = new MockSubscriptionServer();
        mockServer.SimulateMassivePayload = true;

        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_t2_f1_{Guid.NewGuid():N}");
        try
        {
            using var client = new BarryFarSubscriptionClient(null, tempCache);
            var src = new BarryFarSubscriptionSource(1, "Massive.txt", $"{mockServer.BaseUrl}/primary/massive", $"{mockServer.BaseUrl}/cdn/massive");

            var content = await client.FetchWithFallbackAsync(src, useCache: false);
            Assert.True(content.Length > 500000, "Content should be large");

            var nodes = LinkParser.ExtractAndParse(content, out var invalidCount);
            Assert.Equal(10000, nodes.Count, "All 10,000 nodes should be parsed cleanly.");
            Assert.Equal(0, invalidCount);
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }

    [E2ETest("T2_F1_04", 2, "F1", "HTTP redirects (302) followed properly to target URL", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_HttpRedirectHandling()
    {
        using var mockServer = new MockSubscriptionServer();
        mockServer.SimulateRedirect = true;

        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_t2_f1_{Guid.NewGuid():N}");
        try
        {
            using var client = new BarryFarSubscriptionClient(null, tempCache);
            var src = new BarryFarSubscriptionSource(1, "Redirect.txt", $"{mockServer.BaseUrl}/primary/redirect", $"{mockServer.BaseUrl}/cdn/redirect");

            var content = await client.FetchWithFallbackAsync(src, useCache: false);
            Assert.NotNull(content);
            Assert.Contains("vless://", content);
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }

    [E2ETest("T2_F1_05", 2, "F1", "Corrupt or truncated cache file triggers fresh download recovery", "PROJECT §F1")]
    public async Task Test_CorruptCacheRecovery()
    {
        using var mockServer = new MockSubscriptionServer();
        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_t2_f1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempCache);

        // Pre-create a corrupt 0-byte cache file
        var cacheFile = Path.Combine(tempCache, "SubRecover.txt.cache");
        File.WriteAllText(cacheFile, "");

        try
        {
            using var client = new BarryFarSubscriptionClient(null, tempCache);
            var src = new BarryFarSubscriptionSource(1, "SubRecover.txt", $"{mockServer.BaseUrl}/primary/recover", $"{mockServer.BaseUrl}/cdn/recover");

            var content = await client.FetchWithFallbackAsync(src, useCache: true);
            Assert.NotEmpty(content, "Empty cache should be bypassed and refetched.");
            Assert.Equal(1, mockServer.PrimaryHitCount);
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }
}
