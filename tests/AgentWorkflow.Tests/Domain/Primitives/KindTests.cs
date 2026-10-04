using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Primitives;

public class KindTests
{
    public static TheoryData<string, object, Func<string, (object Value, bool IsCustom)>> WellKnown()
    {
        var data = new TheoryData<string, object, Func<string, (object, bool)>>();
        Add(data, ActivityKind.WellKnown, v => new ActivityKind(v), k => k.IsCustom);
        Add(data, ActivityOutcome.WellKnown, v => new ActivityOutcome(v), k => k.IsCustom);
        Add(data, RelationKind.WellKnown, v => new RelationKind(v), k => k.IsCustom);
        Add(data, ViolationCode.WellKnown, v => new ViolationCode(v), k => k.IsCustom);
        return data;
    }

    private static void Add<T>(
        TheoryData<string, object, Func<string, (object, bool)>> data,
        IEnumerable<T> known,
        Func<string, T> parse,
        Func<T, bool> isCustom)
        where T : notnull
    {
        foreach (var k in known)
        {
            data.Add(k.ToString()!, k, v => { var p = parse(v); return (p, isCustom(p)); });
        }
    }

    [Theory]
    [MemberData(nameof(WellKnown))]
    public void Well_known_string_round_trips(string text, object expected, Func<string, (object Value, bool IsCustom)> parse)
    {
        var (value, isCustom) = parse(text);

        value.ShouldBe(expected);
        value.ToString().ShouldBe(text);
        isCustom.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(WellKnown))]
    public void Unknown_or_case_variant_is_custom_without_throwing(string text, object _, Func<string, (object Value, bool IsCustom)> parse)
    {
        foreach (var unknown in new[] { "something-else", text.ToUpperInvariant() })
        {
            var (value, isCustom) = parse(unknown);

            value.ToString().ShouldBe(unknown);
            isCustom.ShouldBeTrue();
        }
    }

    [Fact]
    public void Well_known_sets_match_design()
    {
        ActivityKind.WellKnown.Select(k => k.Value)
            .ShouldBe(["review-pass", "test-run", "merge", "build"]);
        ActivityOutcome.WellKnown.Select(k => k.Value)
            .ShouldBe(["clean", "findings"]);
        RelationKind.WellKnown.Select(k => k.Value)
            .ShouldBe(["depends-on", "blocks", "references", "parent", "child"]);
        ViolationCode.WellKnown.Select(k => k.Value).ShouldBe(
        [
            "not-found", "not-supported", "precondition-failed", "rejected",
            "undeclared-state", "illegal-transition", "ambiguous-transition",
            "role-denied", "lease-held", "guard-failed", "schema-invalid",
            "unreachable-state", "no-file-scope", "out-of-scope",
            "path-outside-root", "no-ready-task", "dependency-unmet",
            "untracked-history", "malformed-lease",
            "undeclared-type", "illegal-child", "hierarchy-cycle",
            "rollup-blocked", "unfired-rollup", "uncommitted-child",
            "legacy-format", "legacy-unparseable", "migration-incomplete",
            "malformed-note", "already-exists", "not-ready", "store-unavailable", "uncommitted-effect", "unknown-assignee", "command-failed",
            "cascade-limit", "cascade-cycle", "section-not-readable",
        ]);
    }

    [Fact]
    public void Every_kind_shares_one_IsCustom()
    {
        Type[] kinds = [typeof(ActivityKind), typeof(ActivityOutcome), typeof(RelationKind), typeof(ViolationCode)];

        kinds.Select(k => k.GetProperty(nameof(ActivityKind.IsCustom))!.DeclaringType)
            .Distinct().ShouldHaveSingleItem();
    }
}
