using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.Fixtures;
using VpnScanner.Tests.E2E.Mocks;
using VpnScanner.Tests.E2E.TestFramework;
using VpnScanner.Core;

namespace VpnScanner.Tests.E2E.Tier1;

public sealed class Test_F1_SubscriptionIngestion
{
    [E2ETest("T1_F1_01", 1, "F1", "Verify all 19 Barry-Far subscription source definitions are present and valid", "ORIGINAL_REQUEST §R3")]
    public void Test_All19SubscriptionSourcesConfigured()
    {
        var sources = BarryFarSubscriptionClient.DefaultSources;
        Assert.Equal(19, sources.Count, "Exactly 19 Barry-Far subscription sources must be pre-configured.");

        for (int i = 1; i <= 19; i++)
        {
            var src = sources.FirstOrDefault(s => s.Index == i);
            Assert.NotNull(src, $"Subscription Sub{i} must be present in default sources.");
            Assert.Equal($"Sub{i}.txt", src!.Name);
            Assert.True(src.PrimaryUrl.StartsWith("https://raw.githubusercontent.com/barry-far/V2ray-Config/main/Sub"), $"Primary URL for Sub{i} must point to raw.githubusercontent.com");
            Assert.True(src.FallbackUrl.StartsWith("https://cdn.jsdelivr.net/gh/barry-far/V2ray-Config@main/Sub"), $"Fallback URL for Sub{i} must point to cdn.jsdelivr.net");
        }
    }

    [E2ETest("T1_F1_02", 1, "F1", "Fetch subscription from primary URL successfully", "ORIGINAL_REQUEST §R3")]
    public async Task Test_FetchPrimarySubscriptionSuccess()
    {
        using var mockServer = new MockSubscriptionServer();
        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_test_cache_{Guid.NewGuid():N}");
        try
        {
            using var client = new BarryFarSubscriptionClient(null, tempCache);
            var source = new BarryFarSubscriptionSource(1, "Sub1.txt", $"{mockServer.BaseUrl}/primary/Sub1.txt", $"{mockServer.BaseUrl}/cdn/Sub1.txt");

            var content = await client.FetchWithFallbackAsync(source, useCache: false);
            Assert.NotNull(content, "Subscription content should not be null.");
            Assert.NotEmpty(content, "Subscription content should not be empty.");
            Assert.Contains("vless://", content, "Downloaded content should contain proxy configurations.");
            Assert.Equal(1, mockServer.PrimaryHitCount, "Primary endpoint should have been accessed.");
            Assert.Equal(0, mockServer.FallbackHitCount, "Fallback CDN endpoint should not have been called when primary succeeds.");
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }

    [E2ETest("T1_F1_03", 1, "F1", "Automatic fallback to CDN mirror when primary URL fails", "ORIGINAL_REQUEST §R3")]
    public async Task Test_FallbackToCdnOnPrimaryFailure()
    {
        using var mockServer = new MockSubscriptionServer();
        mockServer.SimulatePrimaryFailure = true; // Primary returns HTTP 500

        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_test_cache_{Guid.NewGuid():N}");
        try
        {
            using var client = new BarryFarSubscriptionClient(null, tempCache);
            var source = new BarryFarSubscriptionSource(2, "Sub2.txt", $"{mockServer.BaseUrl}/primary/Sub2.txt", $"{mockServer.BaseUrl}/cdn/Sub2.txt");

            var content = await client.FetchWithFallbackAsync(source, useCache: false);
            Assert.NotNull(content, "Content should be recovered via CDN fallback.");
            Assert.NotEmpty(content, "CDN fallback content should not be empty.");
            Assert.Equal(1, mockServer.PrimaryHitCount, "Primary was attempted first.");
            Assert.Equal(1, mockServer.FallbackHitCount, "Fallback CDN was invoked after primary failure.");
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }

    [E2ETest("T1_F1_04", 1, "F1", "Filter and strip comment metadata lines without parsing them as nodes", "PROJECT §F1")]
    public void Test_FilterMetadataHeaders()
    {
        var rawSubscription = string.Join("\n",
            TestFixtures.BarryFarHeader1,
            TestFixtures.BarryFarHeader2,
            TestFixtures.BarryFarHeader3,
            TestFixtures.BarryFarHeader4,
            TestFixtures.ValidVlessReality,
            TestFixtures.ValidTrojan
        );

        var nodes = LinkParser.ExtractAndParse(rawSubscription, out var invalidCount);
        Assert.Equal(2, nodes.Count, "Exactly 2 valid nodes should be parsed from the subscription.");
        Assert.Equal(0, invalidCount, "Metadata lines starting with # should not count as invalid nodes.");
        Assert.True(nodes.Any(n => n.Protocol == "vless"), "VLESS node should be extracted.");
        Assert.True(nodes.Any(n => n.Protocol == "trojan"), "Trojan node should be extracted.");
    }

    [E2ETest("T1_F1_05", 1, "F1", "Verify local disk caching avoids redundant network fetches when cache is fresh", "PROJECT §F1")]
    public async Task Test_LocalDiskCaching()
    {
        using var mockServer = new MockSubscriptionServer();
        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_test_cache_{Guid.NewGuid():N}");
        try
        {
            using var client = new BarryFarSubscriptionClient(null, tempCache);
            var source = new BarryFarSubscriptionSource(3, "Sub3.txt", $"{mockServer.BaseUrl}/primary/Sub3.txt", $"{mockServer.BaseUrl}/cdn/Sub3.txt");

            // 1st fetch: hits network
            var firstContent = await client.FetchWithFallbackAsync(source, useCache: true);
            Assert.Equal(1, mockServer.PrimaryHitCount, "First fetch should hit the network.");

            // 2nd fetch: should hit cache
            var secondContent = await client.FetchWithFallbackAsync(source, useCache: true);
            Assert.Equal(1, mockServer.PrimaryHitCount, "Second fetch must use local cache and avoid extra network request.");
            Assert.Equal(firstContent, secondContent, "Cached content should match first fetch exactly.");
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }
}
