using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Plan-lease conventions and the pure helpers the lease decorator uses. Fields are ordinary item fields (any store persists them);
// the lease is distinct from the claim lease of Contracts/Leases.cs (claimed-by / lease-expires).
internal static class PlanLeaseOps
{
    public const string Lease = "plan-lease";
    public const string Until = "plan-lease-until";

    public static IReadOnlyList<WriteOp> Take(string planId, DateTimeOffset until) =>
        [new SetField(Lease, planId), new SetField(Until, until.ToString("o", CultureInfo.InvariantCulture))];

    public static readonly IReadOnlyList<WriteOp> Clear = [new SetField(Lease, null), new SetField(Until, null)];

    public static bool IsCreate(PlannedStep step) => step.BaseToken == 0 && step.Ops.Count > 0 && step.Ops[0] is CreateItem;

    public static string? Owner(ItemSnapshot item) => item.Fields.TryGetValue(Lease, out var v) ? v as string : null;

    // A lease whose expiry is missing or unparseable counts as expired, so a damaged lease cannot block an item forever.
    public static bool Expired(ItemSnapshot item, DateTimeOffset now) =>
        !(item.Fields.TryGetValue(Until, out var v) && v is string s
          && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var until)
          && until > now);

    public static DateTimeOffset? UntilOf(ItemSnapshot item) =>
        item.Fields.TryGetValue(Until, out var v) && v is string s
        && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var until) ? until : null;

    // Appends the lease clear once; a step that already carries it (resumed logged plan) is left alone.
    public static IReadOnlyList<WriteOp> WithClear(IReadOnlyList<WriteOp> ops) =>
        ops.Any(o => o is SetField { Name: Lease }) ? ops : [.. ops, .. Clear];

    public static IReadOnlyDictionary<string, object?> StripFields(IReadOnlyDictionary<string, object?> fields) =>
        fields.Where(p => p.Key is not (Lease or Until)).ToDictionary(p => p.Key, p => p.Value);

    public static PreImage StripImage(PreImage image) =>
        image.Before is null ? image : image with { Before = image.Before with { Fields = StripFields(image.Before.Fields) } };

    // Same state and same fields ignoring the lease fields: the lease write is ours and changed nothing else.
    public static bool SameContent(ItemSnapshot a, ItemSnapshot b) =>
        a.State == b.State && SameValue(StripFields(a.Fields), StripFields(b.Fields));

    private static bool SameValue(object? a, object? b)
    {
        switch (a, b)
        {
            case (null, null): return true;
            case (null, _) or (_, null): return false;
            case (string x, string y): return x == y;
            case (bool x, bool y): return x == y;
            case (IEnumerable<KeyValuePair<string, object?>> x, IEnumerable<KeyValuePair<string, object?>> y):
                var left = x.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                var right = y.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                return left.Count == right.Count && left.All(p => right.TryGetValue(p.Key, out var o) && SameValue(p.Value, o));
            case (System.Collections.IEnumerable x, System.Collections.IEnumerable y) when a is not string && b is not string:
                var l = x.Cast<object?>().ToList();
                var r = y.Cast<object?>().ToList();
                return l.Count == r.Count && l.Zip(r).All(t => SameValue(t.First, t.Second));
            default:
                return IsNumber(a) && IsNumber(b)
                    && Convert.ToDouble(a, CultureInfo.InvariantCulture) == Convert.ToDouble(b, CultureInfo.InvariantCulture);
        }
    }

    private static bool IsNumber(object v) => v is long or int or short or sbyte or byte or ushort or uint or double or float or decimal;
}
