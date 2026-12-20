using System.Diagnostics;

namespace Mail.App;

/// <summary>
/// Marks a finding of the Slopwatch scan as reviewed and kept, with the reason. The compiler leaves it out.
/// </summary>
/// <param name="rule">The Slopwatch rule, such as <c>SW002</c>.</param>
/// <param name="reason">Why the finding stays.</param>
[Conditional("SLOPWATCH")]
[AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
internal sealed class SlopwatchSuppressAttribute(string rule, string reason) : Attribute
{
    public string Rule { get; } = rule;

    public string Reason { get; } = reason;
}
