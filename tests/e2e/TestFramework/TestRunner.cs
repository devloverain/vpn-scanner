using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace VpnScanner.Tests.E2E.TestFramework;

public sealed class TestRunnerOptions
{
    public int? TierFilter { get; set; }
    public string? FeatureFilter { get; set; }
    public string? SearchFilter { get; set; }
    public bool Verbose { get; set; }
    public bool StopOnFirstFailure { get; set; }
}

public sealed class TestRunner
{
    private readonly Assembly _testAssembly;
    private readonly TestRunnerOptions _options;

    public TestRunner(Assembly testAssembly, TestRunnerOptions? options = null)
    {
        _testAssembly = testAssembly;
        _options = options ?? new TestRunnerOptions();
    }

    public async Task<int> RunAsync()
    {
        var testMethods = DiscoverTests();
        if (testMethods.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("No tests matched the specified criteria.");
            Console.ResetColor();
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("================================================================================");
        Console.WriteLine(" VPN Scanner E2E Test Suite — Automated Opaque-Box Verification Harness");
        Console.WriteLine($" Target Assembly: {_testAssembly.GetName().Name}");
        Console.WriteLine($" Found {testMethods.Count} test cases matching criteria.");
        if (_options.TierFilter.HasValue) Console.WriteLine($" Filter: Tier {_options.TierFilter.Value}");
        if (!string.IsNullOrEmpty(_options.FeatureFilter)) Console.WriteLine($" Filter: Feature {_options.FeatureFilter}");
        if (!string.IsNullOrEmpty(_options.SearchFilter)) Console.WriteLine($" Filter: Search '{_options.SearchFilter}'");
        Console.WriteLine("================================================================================");
        Console.ResetColor();

        var results = new List<TestResult>(testMethods.Count);
        var stopwatch = Stopwatch.StartNew();

        // Group by Tier
        var tierGroups = testMethods.GroupBy(t => t.Attribute.Tier).OrderBy(g => g.Key);

        foreach (var tierGroup in tierGroups)
        {
            Console.ForegroundColor = ConsoleColor.White;
            Console.WriteLine($"\n--- Running Tier {tierGroup.Key} Tests ({tierGroup.Count()} tests) ---");
            Console.ResetColor();

            foreach (var test in tierGroup)
            {
                var result = new TestResult(test.Attribute);
                var testSw = Stopwatch.StartNew();

                try
                {
                    var instance = Activator.CreateInstance(test.Method.DeclaringType!);
                    if (test.Method.ReturnType == typeof(Task))
                    {
                        var task = (Task)test.Method.Invoke(instance, null)!;
                        await task.ConfigureAwait(false);
                    }
                    else
                    {
                        test.Method.Invoke(instance, null);
                    }

                    testSw.Stop();
                    result.Duration = testSw.Elapsed;
                    result.Status = TestStatus.Passed;

                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.Write("  [PASS] ");
                    Console.ResetColor();
                    Console.Write($"{result.Id,-15} {result.Feature,-12} {result.Title}");
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.WriteLine($" ({result.Duration.TotalMilliseconds:F0} ms)");
                    Console.ResetColor();
                }
                catch (Exception ex)
                {
                    testSw.Stop();
                    result.Duration = testSw.Elapsed;
                    result.Status = TestStatus.Failed;

                    var realEx = ex is TargetInvocationException tie && tie.InnerException != null
                        ? tie.InnerException
                        : ex;

                    result.ErrorMessage = realEx.Message;
                    result.StackTrace = realEx.StackTrace;

                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.Write("  [FAIL] ");
                    Console.ResetColor();
                    Console.Write($"{result.Id,-15} {result.Feature,-12} {result.Title}");
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($" ({result.Duration.TotalMilliseconds:F0} ms)");
                    Console.WriteLine($"         Error: {result.ErrorMessage}");
                    Console.ResetColor();

                    if (_options.Verbose && !string.IsNullOrEmpty(result.StackTrace))
                    {
                        Console.ForegroundColor = ConsoleColor.DarkRed;
                        Console.WriteLine($"         StackTrace:\n{result.StackTrace}");
                        Console.ResetColor();
                    }

                    if (_options.StopOnFirstFailure)
                    {
                        results.Add(result);
                        break;
                    }
                }

                results.Add(result);
            }
        }

        stopwatch.Stop();
        PrintSummary(results, stopwatch.Elapsed);

        var failedCount = results.Count(r => r.Status == TestStatus.Failed);
        return failedCount == 0 ? 0 : 1;
    }

    private List<(MethodInfo Method, E2ETestAttribute Attribute)> DiscoverTests()
    {
        var list = new List<(MethodInfo Method, E2ETestAttribute Attribute)>();

        foreach (var type in _testAssembly.GetTypes())
        {
            if (!type.IsClass || type.IsAbstract) continue;

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                var attr = method.GetCustomAttribute<E2ETestAttribute>();
                if (attr == null) continue;

                if (_options.TierFilter.HasValue && attr.Tier != _options.TierFilter.Value)
                    continue;

                if (!string.IsNullOrEmpty(_options.FeatureFilter) &&
                    !attr.Feature.Equals(_options.FeatureFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!string.IsNullOrEmpty(_options.SearchFilter) &&
                    !attr.Id.Contains(_options.SearchFilter, StringComparison.OrdinalIgnoreCase) &&
                    !attr.Title.Contains(_options.SearchFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                list.Add((method, attr));
            }
        }

        return list.OrderBy(t => t.Attribute.Tier)
                   .ThenBy(t => t.Attribute.Feature)
                   .ThenBy(t => t.Attribute.Id)
                   .ToList();
    }

    private static void PrintSummary(List<TestResult> results, TimeSpan totalElapsed)
    {
        var total = results.Count;
        var passed = results.Count(r => r.Status == TestStatus.Passed);
        var failed = results.Count(r => r.Status == TestStatus.Failed);

        Console.WriteLine("\n================================================================================");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine(" TEST EXECUTION SUMMARY TABLE");
        Console.WriteLine("================================================================================");
        Console.ResetColor();

        Console.WriteLine($" {"Tier",-8} | {"Feature",-16} | {"Total",-8} | {"Passed",-8} | {"Failed",-8} | {"Pass Rate",-10}");
        Console.WriteLine("---------+------------------+----------+----------+----------+------------");

        var tierGroups = results.GroupBy(r => r.Tier).OrderBy(g => g.Key);
        foreach (var tg in tierGroups)
        {
            var featGroups = tg.GroupBy(r => r.Feature).OrderBy(g => g.Key);
            foreach (var fg in featGroups)
            {
                var tCount = fg.Count();
                var pCount = fg.Count(r => r.Status == TestStatus.Passed);
                var fCount = fg.Count(r => r.Status == TestStatus.Failed);
                var rate = tCount > 0 ? (double)pCount / tCount * 100 : 0;

                var rateStr = $"{rate:F1}%";
                Console.WriteLine($" Tier {tg.Key,-3} | {fg.Key,-16} | {tCount,-8} | {pCount,-8} | {fCount,-8} | {rateStr,-10}");
            }
        }

        Console.WriteLine("================================================================================");
        if (failed == 0)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($" ALL {passed} TESTS PASSED SUCCESSFULLY! (Total Time: {totalElapsed.TotalSeconds:F2}s)");
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($" {failed} / {total} TESTS FAILED! (Total Time: {totalElapsed.TotalSeconds:F2}s)");
        }
        Console.ResetColor();
        Console.WriteLine("================================================================================\n");
    }
}
