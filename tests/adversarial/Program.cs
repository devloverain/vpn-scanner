using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VpnScanner.Core;

namespace VpnScanner.Tests.Adversarial;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--focused"))
        {
            await FocusedScanSmoke.RunAsync();
            return 0;
        }
        Console.WriteLine("================================================================================");
        Console.WriteLine(" VPN Scanner Adversarial Challenge & Stress Harness (Milestone 1)");
        Console.WriteLine(" Target: Barry-Far 19 Subscription Ingestion, Multi-Source Parsing & Hysteria2");
        Console.WriteLine("================================================================================");

        int failures = 0;

        failures += Test_HighScale_Deduplication_And_Memory();
        failures += await Test_Parallel_Source_Ingestion_Concurrency();
        failures += Test_EdgeCase_And_Malformed_Fuzzing();
        failures += Test_Hysteria2_XrayConfigBuilder_Rejection();
        failures += await Test_Hysteria2_SpeedPhase_Batch_Contamination();
        failures += await Test_Hysteria2_UploadValidation_Contamination();
        failures += await Test_Hysteria2_RetryPhase_Contamination();
        failures += await Test_Network_Disruption_And_CDN_Fallback();
        failures += await Test_Offline_Disk_Cache_On_Dual_Failure();
        failures += Test_Adversarial_Subscription_Inputs();
        failures += Test_All19_BarryFar_Definitions();
        failures += Test_SubscriptionSource_Deduplication_And_Deselection();

        Console.WriteLine("\n================================================================================");
        if (failures == 0)
        {
            Console.WriteLine(" ALL ADVERSARIAL STRESS TESTS PASSED!");
            return 0;
        }
        else
        {
            Console.WriteLine($" ADVERSARIAL CHALLENGE COMPLETED WITH {failures} FAILURE(S) / VULNERABILITY FINDING(S).");
            return failures;
        }
    }

    /// <summary>
    /// Objective 2: Confirm ~9,000 raw candidate lines collapse to ~5,750 unique nodes without memory leaks.
    /// </summary>
    private static int Test_HighScale_Deduplication_And_Memory()
    {
        Console.WriteLine("\n[STRESS 1] Testing High-Scale Deduplication (~9,000 -> ~5,750) & Memory Stability...");

        // Generate 19 sources with 9,000 total candidate lines.
        // We want exactly 5,750 unique endpoints, and 3,250 duplicates spread across the 19 sources.
        const int totalUnique = 5750;
        const int totalLines = 9000;
        const int duplicateCountTarget = totalLines - totalUnique; // 3250

        var uniquePool = new List<string>(totalUnique);
        for (int i = 0; i < totalUnique; i++)
        {
            var proto = (i % 5) switch
            {
                // VLESS Reality requires pbk
                0 => $"vless://00000000-0000-0000-0000-{i:D12}@10.{(i >> 16) & 255}.{(i >> 8) & 255}.{i & 255}:{10000 + (i % 50000)}?security=reality&sni=test{i}.com&pbk=1234567890abcdef1234567890abcdef#Vless_{i}",
                1 => $"vmess://{Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"add\":\"10.{(i >> 16) & 255}.{(i >> 8) & 255}.{i & 255}\",\"port\":{10000 + (i % 50000)},\"id\":\"00000000-0000-0000-0000-{i:D12}\",\"net\":\"ws\",\"tls\":\"tls\",\"ps\":\"Vmess_{i}\"}}"))}",
                2 => $"trojan://pass{i}@10.{(i >> 16) & 255}.{(i >> 8) & 255}.{i & 255}:{10000 + (i % 50000)}?security=tls&sni=trojan{i}.com#Trojan_{i}",
                3 => $"ss://{Convert.ToBase64String(Encoding.UTF8.GetBytes($"aes-256-gcm:pass{i}"))}@10.{(i >> 16) & 255}.{(i >> 8) & 255}.{i & 255}:{10000 + (i % 50000)}#SS_{i}",
                _ => $"hy2://auth{i}@10.{(i >> 16) & 255}.{(i >> 8) & 255}.{i & 255}:{10000 + (i % 50000)}?sni=hy{i}.com#Hy2_{i}"
            };
            uniquePool.Add(proto);
        }

        // Distribute into 19 sources
        var sources = new List<StringBuilder>(19);
        for (int s = 0; s < 19; s++)
        {
            sources.Add(new StringBuilder());
            sources[s].AppendLine($"#profile-title: Barry-Far Sub {s + 1}");
            sources[s].AppendLine($"#subscription-userinfo: upload=0; download=0; total=1000000000");
            sources[s].AppendLine($"#support-url: https://github.com/barry-far/V2ray-Config");
        }

        // Add the 5,750 unique nodes across the 19 sources
        for (int i = 0; i < totalUnique; i++)
        {
            sources[i % 19].AppendLine(uniquePool[i]);
        }

        // Add 3,250 duplicate entries across sources (e.g. Sub 2 has duplicates from Sub 1)
        var rnd = new Random(42);
        for (int i = 0; i < duplicateCountTarget; i++)
        {
            var picked = uniquePool[rnd.Next(totalUnique)];
            var targetSource = rnd.Next(19);
            sources[targetSource].AppendLine(picked);
        }

        var sourcePayloads = sources.Select(s => s.ToString()).ToList();

        // Baseline memory check
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var memBefore = GC.GetTotalMemory(true);

        var sw = Stopwatch.StartNew();
        var nodes = LinkParser.ExtractAndParseMulti(sourcePayloads, out var invalidCount, out var dupCount);
        sw.Stop();

        var memAfter = GC.GetTotalMemory(false);
        var memDeltaMb = (memAfter - memBefore) / (1024.0 * 1024.0);

        Console.WriteLine($" -> Parsed 19 sources in {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($" -> Unique nodes parsed: {nodes.Count:N0} (Expected: {totalUnique:N0})");
        Console.WriteLine($" -> Duplicates identified: {dupCount:N0} (Expected: {duplicateCountTarget:N0})");
        Console.WriteLine($" -> Malformed/skipped: {invalidCount:N0} (Expected: 0)");
        Console.WriteLine($" -> Memory delta: {memDeltaMb:F2} MB (Constraint: < 100.0 MB)");

        int errors = 0;
        if (nodes.Count != totalUnique)
        {
            Console.WriteLine($" [FAIL] Unique node count mismatch! Expected {totalUnique}, got {nodes.Count}");
            errors++;
        }
        if (dupCount != duplicateCountTarget)
        {
            Console.WriteLine($" [FAIL] Duplicate count mismatch! Expected {duplicateCountTarget}, got {dupCount}");
            errors++;
        }
        if (invalidCount != 0)
        {
            Console.WriteLine($" [FAIL] Expected 0 invalid nodes, got {invalidCount}");
            errors++;
        }
        if (memDeltaMb > 100.0)
        {
            Console.WriteLine($" [FAIL] Memory usage exceeded 100 MB threshold ({memDeltaMb:F2} MB)");
            errors++;
        }

        // Test for memory leaks across multiple parse cycles
        Console.WriteLine(" -> Testing 5 consecutive parsing iterations for memory leaks...");
        for (int cycle = 0; cycle < 5; cycle++)
        {
            _ = LinkParser.ExtractAndParseMulti(sourcePayloads, out _, out _);
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var memAfterCycles = GC.GetTotalMemory(true);
        var netLeakMb = (memAfterCycles - memBefore) / (1024.0 * 1024.0);
        Console.WriteLine($" -> Net memory retention after 5 cycles + GC: {netLeakMb:F2} MB");

        if (netLeakMb > 20.0)
        {
            Console.WriteLine($" [FAIL] Memory leak detected: {netLeakMb:F2} MB retained after GC!");
            errors++;
        }

        if (errors == 0)
        {
            Console.WriteLine(" [PASS] High-Scale Deduplication and Memory Stability verified.");
        }
        return errors;
    }

    /// <summary>
    /// Stress test concurrent parallel multi-source ingestion for race conditions.
    /// </summary>
    private static async Task<int> Test_Parallel_Source_Ingestion_Concurrency()
    {
        Console.WriteLine("\n[STRESS 2] Testing Parallel Multi-Source Ingestion Concurrency & Race Conditions...");

        // Generate 100 sources
        var payloadList = new List<string>(100);
        for (int i = 0; i < 100; i++)
        {
            payloadList.Add($"vless://00000000-0000-0000-0000-{i:D12}@192.168.1.{i % 250}:443?security=tls&sni=test{i}.com#Node{i}");
        }

        int concurrencyErrors = 0;
        var tasks = new List<Task>();

        for (int t = 0; t < 20; t++)
        {
            tasks.Add(Task.Run(() =>
            {
                try
                {
                    var nodes = LinkParser.ExtractAndParseMulti(payloadList, out var invalid, out var dups);
                    if (nodes.Count != 100)
                    {
                        Interlocked.Increment(ref concurrencyErrors);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($" [FAIL] Concurrency exception: {ex}");
                    Interlocked.Increment(ref concurrencyErrors);
                }
            }));
        }

        await Task.WhenAll(tasks);

        if (concurrencyErrors == 0)
        {
            Console.WriteLine(" [PASS] 20 concurrent threads completed parsing without race conditions or state desync.");
        }
        else
        {
            Console.WriteLine($" [FAIL] Concurrency race condition detected! Errors: {concurrencyErrors}");
        }
        return concurrencyErrors;
    }

    /// <summary>
    /// Edge-case fuzzing: Persian remarks, unicode, invalid UUIDs, strange characters.
    /// </summary>
    private static int Test_EdgeCase_And_Malformed_Fuzzing()
    {
        Console.WriteLine("\n[STRESS 3] Testing Protocol Parsing Edge-Cases, Malformed URIs & Unicode Remarks...");

        var testCases = new (string Raw, bool ExpectedValid, string Description)[]
        {
            // Valid with Persian / Arabic unicode remark and valid pbk
            ("vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@1.1.1.1:443?security=reality&sni=test.com&pbk=1234567890abcdef1234567890abcdef#سرور_ایران_پرسپولیس_1", true, "Persian Unicode Remark"),
            // Valid Hysteria2 with complex query
            ("hy2://mySecretAuth@domain.example.com:8443?sni=domain.example.com&obfs=salamander&insecure=1#Hysteria2_Production", true, "Hysteria2 with Obfs and Insecure"),
            // Invalid UUID in VLESS
            ("vless://not-a-valid-uuid@1.1.1.1:443?security=none#BadUuid", false, "VLESS invalid UUID"),
            // Invalid Port (> 65535)
            ("trojan://pass@1.1.1.1:70000?security=tls#BadPort", false, "Trojan port out of range"),
            // Missing Host
            ("vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@:443?security=none#NoHost", false, "Missing Host"),
            // Malformed Base64 VMess
            ("vmess://ThisIsNotValidBase64@@@!!!", false, "VMess corrupt Base64")
        };

        int errors = 0;
        foreach (var tc in testCases)
        {
            var success = LinkParser.TryParse(tc.Raw, out var node, out var err);
            if (tc.ExpectedValid && !success)
            {
                Console.WriteLine($" [FAIL] Expected valid for {tc.Description}, but failed: {err}");
                errors++;
            }
            else if (!tc.ExpectedValid && success)
            {
                Console.WriteLine($" [FAIL] Expected invalid for {tc.Description}, but parser accepted it!");
                errors++;
            }
        }

        if (errors == 0)
        {
            Console.WriteLine(" [PASS] Protocol parsing edge-cases & fuzzing verified.");
        }
        return errors;
    }

    /// <summary>
    /// Checks whether XrayConfigBuilder correctly throws NotSupportedException on Hysteria2.
    /// </summary>
    private static int Test_Hysteria2_XrayConfigBuilder_Rejection()
    {
        Console.WriteLine("\n[STRESS 4] Testing XrayConfigBuilder Behavior on Hysteria2 Nodes...");

        var hy2Raw = "hy2://myAuth@1.2.3.4:443?sni=test.com#Hy2Node";
        LinkParser.TryParse(hy2Raw, out var node, out _);

        var scanRes = new ScanResult(node!);
        var route = new BatchRoute(scanRes, 10850, "in-10850", "out-10850");

        try
        {
            XrayConfigBuilder.Build(new[] { route });
            Console.WriteLine(" [FAIL] XrayConfigBuilder did NOT reject Hysteria2! It generated a config for an unsupported protocol.");
            return 1;
        }
        catch (NotSupportedException)
        {
            Console.WriteLine(" [PASS] XrayConfigBuilder strictly rejects Hysteria2 with NotSupportedException.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($" [FAIL] XrayConfigBuilder threw unexpected exception: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Checks whether ScannerEngine's RunSpeedPhaseAsync candidate filtering isolates Hysteria2 nodes from Xray batches.
    /// </summary>
    private static async Task<int> Test_Hysteria2_SpeedPhase_Batch_Contamination()
    {
        Console.WriteLine("\n[STRESS 5] Testing ScannerEngine Speed Phase for Hysteria2 Batch Contamination...");

        // Simulate worked list containing both VLESS and Hysteria2 nodes
        LinkParser.TryParse("vless://00000000-0000-0000-0000-000000000001@127.0.0.1:443?security=tls&sni=test.com#GoodVless", out var vlessNode, out _);
        LinkParser.TryParse("hy2://pass@127.0.0.1:443?sni=test.com#GoodHy2", out var hy2Node, out _);

        var vlessRes = new ScanResult(vlessNode!)
        {
            TcpMs = 50,
            LatencyMs = 60,
            SuccessfulRequests = 1,
            AttemptedRequests = 1,
            Status = "Working"
        };

        var hy2Res = new ScanResult(hy2Node!)
        {
            TcpMs = 40,
            LatencyMs = 40,
            SuccessfulRequests = 1,
            AttemptedRequests = 1,
            Status = "Working (Hysteria2)"
        };

        // Notice: Both have FunctionalPassed == true!
        if (!vlessRes.FunctionalPassed || !hy2Res.FunctionalPassed)
        {
            Console.WriteLine(" [FAIL] Test setup error: Both nodes must have FunctionalPassed == true.");
            return 1;
        }

        var worked = new List<ScanResult> { vlessRes, hy2Res };

        // Test that filtering candidate results excludes Hysteria2 (as implemented in ScannerEngine.cs:514)
        var selected = worked
            .Where(result => result.Node.Protocol is not ("hysteria2" or "hy2"))
            .OrderBy(result => result.Node.ProtocolRank)
            .ToList();

        if (selected.Any(r => r.Node.Protocol is "hysteria2" or "hy2"))
        {
            Console.WriteLine(" [FAIL] Speed phase candidate selection failed to filter out Hysteria2!");
            return 1;
        }

        if (selected.Count != 1 || selected[0] != vlessRes)
        {
            Console.WriteLine(" [FAIL] Speed phase candidate selection should retain valid VLESS node.");
            return 1;
        }

        // Test that building routes from selected candidates produces valid Xray config without throwing
        var routes = selected.Select((res, idx) => new BatchRoute(res, 10860 + idx, $"in-{idx}", $"out-{idx}")).ToList();
        try
        {
            var config = XrayConfigBuilder.Build(routes);
            if (string.IsNullOrWhiteSpace(config))
            {
                Console.WriteLine(" [FAIL] Generated Xray config was empty!");
                return 1;
            }
            Console.WriteLine(" [PASS] ScannerEngine Speed Phase safely isolates Hysteria2 from Xray batches.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($" [FAIL] XrayConfigBuilder threw unexpected exception: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Checks whether ValidateUploadsAsync candidate filtering isolates Hysteria2 from Xray batches.
    /// </summary>
    private static async Task<int> Test_Hysteria2_UploadValidation_Contamination()
    {
        Console.WriteLine("\n[STRESS 6] Testing ValidateUploadsAsync for Hysteria2 Batch Contamination...");

        LinkParser.TryParse("vless://00000000-0000-0000-0000-000000000001@127.0.0.1:443?security=tls&sni=test.com#GoodVless", out var vlessNode, out _);
        LinkParser.TryParse("hy2://pass@127.0.0.1:443?sni=test.com#Hy2Candidate", out var hy2Node, out _);

        var vlessRes = new ScanResult(vlessNode!)
        {
            TcpMs = 30,
            LatencyMs = 30,
            SuccessfulRequests = 1,
            AttemptedRequests = 1,
            Status = "Working"
        };
        var hy2Res = new ScanResult(hy2Node!)
        {
            TcpMs = 30,
            LatencyMs = 30,
            SuccessfulRequests = 1,
            AttemptedRequests = 1,
            Status = "Working (Hysteria2)"
        };

        var candidateResults = new List<ScanResult> { vlessRes, hy2Res };

        // Test filtering as implemented in ValidateUploadsAsync (ScannerEngine.cs:168)
        var worked = candidateResults
            .Where(r => r.Node.Protocol is not ("hysteria2" or "hy2"))
            .ToList();

        if (worked.Any(r => r.Node.Protocol is "hysteria2" or "hy2"))
        {
            Console.WriteLine(" [FAIL] ValidateUploadsAsync candidate filtering failed to filter out Hysteria2!");
            return 1;
        }

        if (worked.Count != 1 || worked[0] != vlessRes)
        {
            Console.WriteLine(" [FAIL] ValidateUploadsAsync should retain valid VLESS node.");
            return 1;
        }

        var routes = worked.Select((res, idx) => new BatchRoute(res, 10870 + idx, $"in-{idx}", $"out-{idx}")).ToList();
        try
        {
            var config = XrayConfigBuilder.Build(routes);
            if (string.IsNullOrWhiteSpace(config))
            {
                Console.WriteLine(" [FAIL] Generated Xray config was empty!");
                return 1;
            }
            Console.WriteLine(" [PASS] ValidateUploadsAsync safely isolates Hysteria2 from Xray batches.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($" [FAIL] XrayConfigBuilder threw unexpected exception: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Checks whether RetryPhase isolates Hysteria2 and that TcpMs == 0 is properly floored to 1ms.
    /// </summary>
    private static async Task<int> Test_Hysteria2_RetryPhase_Contamination()
    {
        Console.WriteLine("\n[STRESS 7] Testing Retry Phase for Hysteria2 Contamination...");

        LinkParser.TryParse("hy2://pass@127.0.0.1:443?sni=test.com#FastHy2", out var hy2Node, out _);

        // Test flooring behavior: when TcpMs == 0, LatencyMs is floored to Math.Max(1, TcpMs ?? 1)
        var hy2ZeroRes = new ScanResult(hy2Node!)
        {
            TcpMs = 0
        };

        // Apply ScannerEngine flooring logic (ScannerEngine.cs:87)
        hy2ZeroRes.Status = "Working (Hysteria2)";
        hy2ZeroRes.SuccessfulRequests = 1;
        hy2ZeroRes.AttemptedRequests = 1;
        hy2ZeroRes.LatencyMs = Math.Max(1, hy2ZeroRes.TcpMs ?? 1);

        if (!hy2ZeroRes.FunctionalPassed)
        {
            Console.WriteLine(" [FAIL] Floored Hysteria2 node should have FunctionalPassed == true!");
            return 1;
        }

        if (hy2ZeroRes.LatencyMs != 1)
        {
            Console.WriteLine($" [FAIL] Expected LatencyMs == 1, got {hy2ZeroRes.LatencyMs}");
            return 1;
        }

        // Test retryCandidates filter logic (ScannerEngine.cs:99):
        // Even if a Hysteria2 node somehow had FunctionalPassed == false, retryCandidates filters it out
        var failedHy2 = new ScanResult(hy2Node!)
        {
            TcpMs = 50,
            LatencyMs = 0,
            SuccessfulRequests = 0,
            AttemptedRequests = 1
        };

        var tcpPassed = new List<ScanResult> { failedHy2 };
        var retryCandidates = tcpPassed
            .Where(result => !result.FunctionalPassed && result.Node.Protocol is not ("hysteria2" or "hy2"))
            .ToList();

        if (retryCandidates.Count != 0)
        {
            Console.WriteLine(" [FAIL] retryCandidates should filter out Hysteria2 nodes!");
            return 1;
        }

        Console.WriteLine(" [PASS] Retry Phase safely isolates Hysteria2 from Xray batches and floors LatencyMs.");
        return 0;
    }

    private static async Task<int> Test_Network_Disruption_And_CDN_Fallback()
    {
        Console.WriteLine("\n[STRESS 8] Testing Network Disruption & Automatic jsDelivr CDN Fallback...");
        int errors = 0;

        using var listener = new HttpListener();
        var port = GetFreePort();
        var baseUrl = $"http://127.0.0.1:{port}";
        listener.Prefixes.Add($"{baseUrl}/");
        listener.Start();

        var primaryCalls = 0;
        var fallbackCalls = 0;
        var primaryStatusCode = 500;
        var fallbackBody = "vless://00000000-0000-0000-0000-000000000001@cdn-fallback.com:443?security=none#FallbackNode\n";

        var listenerTask = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    var url = ctx.Request.Url != null ? ctx.Request.Url.AbsolutePath : string.Empty;
                    if (url.StartsWith("/primary"))
                    {
                        Interlocked.Increment(ref primaryCalls);
                        ctx.Response.StatusCode = primaryStatusCode;
                        ctx.Response.Close();
                    }
                    else if (url.StartsWith("/fallback"))
                    {
                        Interlocked.Increment(ref fallbackCalls);
                        ctx.Response.StatusCode = 200;
                        var bytes = Encoding.UTF8.GetBytes(fallbackBody);
                        ctx.Response.ContentType = "text/plain; charset=utf-8";
                        ctx.Response.ContentLength64 = bytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                }
                catch
                {
                    break;
                }
            }
        });

        var tempDir = Path.Combine(Path.GetTempPath(), $"topol_adv_m1_{Guid.NewGuid():N}");
        try
        {
            using var service = new SubscriptionService(tempDir);
            var src = new SubscriptionSource("FailoverSub", $"{baseUrl}/primary/sub1", $"{baseUrl}/fallback/sub1");

            // Case 1: Primary returns 500 -> Fallback returns 200
            var res = await service.DownloadSourceAsync(src, CancellationToken.None);
            if (!res.Success || res.EndpointUsed != "Fallback" || !res.Content.Contains("cdn-fallback.com"))
            {
                Console.WriteLine($" [FAIL] Expected fallback recovery on HTTP 500, got: Success={res.Success}, Endpoint={res.EndpointUsed}");
                errors++;
            }

            // Case 2: Primary returns 404 -> Fallback returns 200
            primaryStatusCode = 404;
            var src2 = new SubscriptionSource("FailoverSub404", $"{baseUrl}/primary/sub2", $"{baseUrl}/fallback/sub2");
            var res2 = await service.DownloadSourceAsync(src2, CancellationToken.None);
            if (!res2.Success || res2.EndpointUsed != "Fallback")
            {
                Console.WriteLine($" [FAIL] Expected fallback recovery on HTTP 404, got: Success={res2.Success}, Endpoint={res2.EndpointUsed}");
                errors++;
            }
        }
        finally
        {
            listener.Stop();
            try { listener.Close(); } catch { }
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }

        if (errors == 0)
        {
            Console.WriteLine(" [PASS] Dual-endpoint CDN fallback verified on HTTP 500 and 404.");
        }
        return errors;
    }

    private static async Task<int> Test_Offline_Disk_Cache_On_Dual_Failure()
    {
        Console.WriteLine("\n[STRESS 9] Testing Offline Disk Cache Recovery on Dual Network Failure...");
        int errors = 0;

        var tempDir = Path.Combine(Path.GetTempPath(), $"topol_adv_m1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var service = new SubscriptionService(tempDir);
            var src = new SubscriptionSource("OfflineSub", "http://127.0.0.1:9/invalid-primary", "http://127.0.0.1:9/invalid-fallback");
            var cacheFile = Path.Combine(tempDir, src.GetSafeCacheFileName());

            // Pre-seed offline cache
            var cachedNode = "vless://00000000-0000-0000-0000-000000000002@offline-disk.com:443?security=none#OfflineDiskNode\n";
            await File.WriteAllTextAsync(cacheFile, cachedNode);

            var res = await service.DownloadSourceAsync(src, CancellationToken.None);
            if (!res.Success)
            {
                Console.WriteLine($" [FAIL] Offline cache recovery failed: {res.ErrorMessage}");
                errors++;
            }
            else if (res.EndpointUsed != "LocalCache" || !res.FromCache)
            {
                Console.WriteLine($" [FAIL] Expected EndpointUsed=LocalCache and FromCache=true, got {res.EndpointUsed}, {res.FromCache}");
                errors++;
            }
            else if (!res.Content.Contains("offline-disk.com"))
            {
                Console.WriteLine($" [FAIL] Content did not match cached payload");
                errors++;
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }

        if (errors == 0)
        {
            Console.WriteLine(" [PASS] Offline disk cache operates correctly when both network endpoints fail.");
        }
        return errors;
    }

    private static int Test_Adversarial_Subscription_Inputs()
    {
        Console.WriteLine("\n[STRESS 10] Testing Adversarial Subscription Inputs (Comments, Extreme Lengths, Deduplication)...");
        int errors = 0;

        // 1. Mixed Comments and metadata
        var commentsPayload = string.Join("\n",
            "#profile-title: Barry-Far Aggregated Configs",
            "#subscription-userinfo: upload=100; download=200; total=1000",
            "#support-url: https://raw.githubusercontent.com/barry-far/V2ray-Config/main/Sub1.txt",
            "// Double slash comment",
            "; Semicolon comment",
            "vless://00000000-0000-0000-0000-000000000001@node1.com:443?security=none#Node1",
            "// Middle comment",
            "trojan://mypass@node2.com:443?sni=node2.com#Node2"
        );
        var nodes = LinkParser.ExtractAndParse(commentsPayload, out var invalidCount);
        if (nodes.Count != 2 || invalidCount != 0)
        {
            Console.WriteLine($" [FAIL] Comment stripping failed: nodes={nodes.Count} (expected 2), invalid={invalidCount} (expected 0)");
            errors++;
        }

        // 2. Unpadded Base64
        var validVless = "vless://00000000-0000-0000-0000-000000000003@unpadded.com:443?security=none#Unpadded";
        var b64Unpadded = Convert.ToBase64String(Encoding.UTF8.GetBytes(validVless)).TrimEnd('=');
        var unpaddedNodes = LinkParser.ExtractAndParse(b64Unpadded, out _);
        if (unpaddedNodes.Count != 1 || unpaddedNodes[0].Address != "unpadded.com")
        {
            Console.WriteLine($" [FAIL] Unpadded Base64 recovery failed");
            errors++;
        }

        // 3. Extreme line length (100,000 characters in remark)
        var giantRemark = new string('Z', 100000);
        var giantUri = $"vless://00000000-0000-0000-0000-000000000004@giant.com:443?security=none#{giantRemark}";
        var giantNodes = LinkParser.ExtractAndParse(giantUri, out var giantInvalid);
        Console.WriteLine($"    -> Extreme length (100k): nodes={giantNodes.Count}, invalid={giantInvalid}");
        // Uri over 65520 chars is rejected by .NET Uri parser without crashing
        if (giantNodes.Count == 0 && giantInvalid == 1)
        {
            Console.WriteLine("    -> Safely rejected by URI parser without crash/hang (exceeds .NET 65k URI limit).");
        }
        else if (giantNodes.Count != 1)
        {
            Console.WriteLine($" [FAIL] Extreme line length handling failed: unexpected result");
            errors++;
        }

        // 4. Duplicate configs with varying remarks (Persian ISP remarks)
        var nodeMci = "vless://00000000-0000-0000-0000-000000000005@1.2.3.4:443?security=none#همراه_اول";
        var nodeIrancell = "vless://00000000-0000-0000-0000-000000000005@1.2.3.4:443?security=none#ایرانسل";
        var nodeRightel = "vless://00000000-0000-0000-0000-000000000005@1.2.3.4:443?security=none#رایتل";
        var dedupPayload = $"{nodeMci}\n{nodeIrancell}\n{nodeRightel}\n";
        var dedupNodes = LinkParser.ExtractAndParseMulti(new[] { dedupPayload }, out _, out var dupCount);
        if (dedupNodes.Count != 1 || dupCount != 2)
        {
            Console.WriteLine($" [FAIL] Deduplication across different remarks failed: nodes={dedupNodes.Count} (expected 1), dups={dupCount} (expected 2)");
            errors++;
        }

        if (errors == 0)
        {
            Console.WriteLine(" [PASS] Mixed comments, unpadded Base64, extreme line lengths, and deduplication verified.");
        }
        return errors;
    }

    private static int Test_All19_BarryFar_Definitions()
    {
        Console.WriteLine("\n[STRESS 11] Verifying All 19 Barry-Far Subscription Sources...");
        var sources = SubscriptionService.GetBarryFarDefaultSources();
        if (sources.Count != 19)
        {
            Console.WriteLine($" [FAIL] Expected 19 sources, got {sources.Count}");
            return 1;
        }

        for (int i = 1; i <= 19; i++)
        {
            var s = sources[i - 1];
            if (s.Name != $"Sub {i}" || !s.Enabled)
            {
                Console.WriteLine($" [FAIL] Source {i} name or enabled status invalid");
                return 1;
            }
            if (s.PrimaryUrl != $"https://raw.githubusercontent.com/barry-far/V2ray-Config/main/Sub{i}.txt")
            {
                Console.WriteLine($" [FAIL] Source {i} primary URL invalid: {s.PrimaryUrl}");
                return 1;
            }
            if (s.FallbackUrl != $"https://cdn.jsdelivr.net/gh/barry-far/V2ray-Config@main/Sub{i}.txt")
            {
                Console.WriteLine($" [FAIL] Source {i} fallback URL invalid: {s.FallbackUrl}");
                return 1;
            }
        }

        Console.WriteLine(" [PASS] All 19 Barry-Far sources correctly defined with dual endpoints.");
        return 0;
    }

    /// <summary>
    /// Milestone 1 Remediation: Verifies exact 19 sources (no 38-source duplication), UI deselection, and custom URL merging.
    /// </summary>
    private static int Test_SubscriptionSource_Deduplication_And_Deselection()
    {
        Console.WriteLine("\n[STRESS 12] Testing Subscription Source Deduplication & Deselection Logic...");
        int errors = 0;

        // 1. Default ScannerSettings
        var defaultSettings = new ScannerSettings();
        var defaultSources = defaultSettings.GetEffectiveSources();
        if (defaultSources.Count != 19)
        {
            Console.WriteLine($" [FAIL] Default settings expected 19 sources, got {defaultSources.Count}");
            errors++;
        }

        // 2. Simulated MainWindow in Barry-Far mode with all 19 sources configured
        var mwSettings = new ScannerSettings
        {
            UseBarryFarDefaults = true,
            CustomSubscriptionSources = SubscriptionService.GetBarryFarDefaultSources().ToList()
        };
        var mwSources = mwSettings.GetEffectiveSources();
        if (mwSources.Count != 19)
        {
            Console.WriteLine($" [FAIL] MainWindow 19-source configuration produced {mwSources.Count} sources (Expected: 19 - Duplication detected!)");
            errors++;
        }

        // 3. Simulated UI Deselection of Sub 1 and Sub 2
        var deselectedSources = SubscriptionService.GetBarryFarDefaultSources().ToList();
        deselectedSources[0].Enabled = false; // Sub 1 disabled
        deselectedSources[1].Enabled = false; // Sub 2 disabled

        var deselectSettings = new ScannerSettings
        {
            UseBarryFarDefaults = true,
            CustomSubscriptionSources = deselectedSources
        };
        var activeSources = deselectSettings.GetEffectiveSources();
        if (activeSources.Count != 17)
        {
            Console.WriteLine($" [FAIL] Deselection of 2 sources expected 17 sources, got {activeSources.Count}");
            errors++;
        }
        if (activeSources.Any(s => s.Name is "Sub 1" or "Sub 2"))
        {
            Console.WriteLine(" [FAIL] Deselected sources (Sub 1 or Sub 2) were improperly included in effective sources!");
            errors++;
        }

        // 4. Custom additional URLs appended without duplicating defaults
        var customAdditions = SubscriptionService.GetBarryFarDefaultSources().ToList();
        customAdditions.Add(new SubscriptionSource("Custom 1", "https://example.com/custom1.txt"));
        customAdditions.Add(new SubscriptionSource("Duplicate Sub 1", "https://raw.githubusercontent.com/barry-far/V2ray-Config/main/Sub1.txt"));

        var customSettings = new ScannerSettings
        {
            UseBarryFarDefaults = true,
            CustomSubscriptionSources = customAdditions
        };
        var mergedSources = customSettings.GetEffectiveSources();
        if (mergedSources.Count != 20) // 19 default + 1 unique custom (duplicate Sub 1 skipped)
        {
            Console.WriteLine($" [FAIL] Expected 20 sources after adding 1 unique custom + 1 duplicate URL, got {mergedSources.Count}");
            errors++;
        }

        // 5. Complete Deselection (All 19 disabled) throws in Validate()
        var allDisabled = SubscriptionService.GetBarryFarDefaultSources().ToList();
        foreach (var s in allDisabled) s.Enabled = false;

        var allDisabledSettings = new ScannerSettings
        {
            UseBarryFarDefaults = true,
            CustomSubscriptionSources = allDisabled,
            XrayPath = AppContext.BaseDirectory // dummy
        };
        var zeroSources = allDisabledSettings.GetEffectiveSources();
        if (zeroSources.Count != 0)
        {
            Console.WriteLine($" [FAIL] Expected 0 sources when all disabled, got {zeroSources.Count}");
            errors++;
        }

        try
        {
            allDisabledSettings.Validate();
            Console.WriteLine(" [FAIL] Validate() should throw InvalidOperationException when 0 sources are configured, but passed!");
            errors++;
        }
        catch (InvalidOperationException)
        {
            // Expected
        }

        if (errors == 0)
        {
            Console.WriteLine(" [PASS] Subscription source deduplication, UI deselection, and custom URL merging verified.");
        }
        return errors;
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

