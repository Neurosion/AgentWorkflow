using System.Numerics;
using System.Text.RegularExpressions;

namespace AgentWorkflow.Application.Enforcement.Claiming;

// Digit runs compare as numbers, so `-T2` sorts before `-T10`.
internal sealed partial class NaturalIdComparer : IComparer<string>
{
    public static readonly NaturalIdComparer Instance = new();

    [GeneratedRegex("[0-9]+|[^0-9]+")]
    private static partial Regex Runs();

    public int Compare(string? x, string? y)
    {
        if (x is null || y is null)
        {
            return string.CompareOrdinal(x, y);
        }

        var a = Runs().Matches(x);
        var b = Runs().Matches(y);
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            var (left, right) = (a[i].Value, b[i].Value);
            var order = char.IsAsciiDigit(left[0]) && char.IsAsciiDigit(right[0])
                ? BigInteger.Parse(left).CompareTo(BigInteger.Parse(right))
                : string.CompareOrdinal(left, right);
            if (order != 0)
            {
                return order;
            }
        }

        return a.Count != b.Count ? a.Count.CompareTo(b.Count) : string.CompareOrdinal(x, y);
    }
}
