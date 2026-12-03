using System;
using System.Reflection;
using System.Threading.Tasks;
using VpnScanner.Tests.E2E.TestFramework;

namespace VpnScanner.Tests.E2E;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var options = new TestRunnerOptions();

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i].ToLowerInvariant();
            if ((arg == "--tier" || arg == "-t") && i + 1 < args.Length && int.TryParse(args[i + 1], out var tier))
            {
                options.TierFilter = tier;
                i++;
            }
            else if ((arg == "--feature" || arg == "-f") && i + 1 < args.Length)
            {
                options.FeatureFilter = args[i + 1];
                i++;
            }
            else if ((arg == "--search" || arg == "-s") && i + 1 < args.Length)
            {
                options.SearchFilter = args[i + 1];
                i++;
            }
            else if (arg == "--verbose" || arg == "-v")
            {
                options.Verbose = true;
            }
            else if (arg == "--stop-on-fail")
            {
                options.StopOnFirstFailure = true;
            }
            else if (arg == "--help" || arg == "-h")
            {
                PrintHelp();
                return 0;
            }
        }

        var runner = new TestRunner(Assembly.GetExecutingAssembly(), options);
        return await runner.RunAsync().ConfigureAwait(false);
    }

    private static void PrintHelp()
    {
        Console.WriteLine(@"VPN Scanner E2E Automated Test Runner
Usage: dotnet run --project tests/e2e/VpnScanner.Tests.E2E.csproj -- [options]

Options:
  -t, --tier <1-4>       Filter tests by tier (1: Features, 2: Boundary, 3: Combinations, 4: Real-World)
  -f, --feature <name>   Filter tests by feature name (e.g. F1, F2, F3, F4, F5, F6, F7, CrossFeature, RealWorld)
  -s, --search <term>    Filter tests matching ID or title substring
  -v, --verbose          Display verbose stack traces on failures
      --stop-on-fail     Halt test execution immediately on the first failure
  -h, --help             Display this help message
");
    }
}
