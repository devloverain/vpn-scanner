using System;

namespace VpnScanner.Tests.E2E.TestFramework;

[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class E2ETestAttribute : Attribute
{
    public string Id { get; }
    public int Tier { get; }
    public string Feature { get; }
    public string Title { get; }
    public string Requirement { get; }

    public E2ETestAttribute(string id, int tier, string feature, string title, string requirement = "")
    {
        Id = id;
        Tier = tier;
        Feature = feature;
        Title = title;
        Requirement = requirement;
    }
}
