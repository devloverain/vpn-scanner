using System;

namespace VpnScanner.Tests.E2E.TestFramework;

public enum TestStatus
{
    Passed,
    Failed,
    Skipped
}

public sealed class TestResult
{
    public string Id { get; }
    public int Tier { get; }
    public string Feature { get; }
    public string Title { get; }
    public string Requirement { get; }
    public TestStatus Status { get; set; }
    public TimeSpan Duration { get; set; }
    public string? ErrorMessage { get; set; }
    public string? StackTrace { get; set; }

    public TestResult(E2ETestAttribute attr)
    {
        Id = attr.Id;
        Tier = attr.Tier;
        Feature = attr.Feature;
        Title = attr.Title;
        Requirement = attr.Requirement;
        Status = TestStatus.Skipped;
    }
}
