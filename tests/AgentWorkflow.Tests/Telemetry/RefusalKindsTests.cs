using System.Reflection;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// Each refusal code belongs to one class: misuse, rule or system. Unlisted codes are workflow-raised rules.
public sealed class RefusalKindsTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 17, 12, 0, 0, TimeSpan.Zero);

    private static IEnumerable<string> Constants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!);

    private static CallRecord Call(bool error, params string[] codes) =>
        new(At, "submit", "default", "dev", "a1", null, error, 1, 1, 1, 0, ViolationCodes: codes.Length == 0 ? null : codes);

    [Fact]
    public void Every_core_code_is_in_exactly_one_class()
    {
        foreach (var code in Constants(typeof(ViolationCode)).Concat(Constants(typeof(PlanCodes))))
        {
            var memberships = new[] { RefusalKinds.MisuseCodes, RefusalKinds.RuleCodes, RefusalKinds.SystemCodes }.Count(set => set.Contains(code));
            memberships.ShouldBe(1, $"'{code}' must be in exactly one refusal class");
        }
    }

    [Fact]
    public void The_classes_are_disjoint() =>
        RefusalKinds.MisuseCodes.Intersect(RefusalKinds.RuleCodes)
            .Concat(RefusalKinds.MisuseCodes.Intersect(RefusalKinds.SystemCodes))
            .Concat(RefusalKinds.RuleCodes.Intersect(RefusalKinds.SystemCodes)).ShouldBeEmpty();

    [Fact]
    public void Application_and_composition_codes_have_their_listed_class()
    {
        RefusalKinds.Of("invalid-argument").ShouldBe(RefusalKinds.Misuse);
        RefusalKinds.Of(ItemScope.OutOfScope).ShouldBe(RefusalKinds.Misuse);
        RefusalKinds.Of("invalid-token").ShouldBe(RefusalKinds.Misuse);
        RefusalKinds.Of(ToolReply.InternalError).ShouldBe(RefusalKinds.System);
        RefusalKinds.Of(ResilientStore.CircuitOpen).ShouldBe(RefusalKinds.System);
        RefusalKinds.Of(EngineReader.UnknownParent).ShouldBe(RefusalKinds.System);
    }

    [Theory]
    [InlineData("my-workflow-code")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Schema-Invalid")]
    public void An_unlisted_code_is_a_rule_and_the_lookup_is_case_sensitive(string code) => RefusalKinds.Of(code).ShouldBe(RefusalKinds.Rule);

    [Fact]
    public void A_call_takes_misuse_over_rule_over_system()
    {
        RefusalKinds.Of(Call(true, ViolationCode.SchemaInvalid, ViolationCode.GuardFailed)).ShouldBe(RefusalKinds.Misuse);
        RefusalKinds.Of(Call(true, ViolationCode.GuardFailed, ViolationCode.StoreUnavailable)).ShouldBe(RefusalKinds.Rule);
        RefusalKinds.Of(Call(true, ViolationCode.StoreUnavailable)).ShouldBe(RefusalKinds.System);
        RefusalKinds.Of(Call(true)).ShouldBe(RefusalKinds.System);
        RefusalKinds.Of(Call(false)).ShouldBe(RefusalKinds.Ok);
        RefusalKinds.Of(Call(false, ViolationCode.SchemaInvalid)).ShouldBe(RefusalKinds.Ok);
    }

    [Fact]
    public void Stats_group_by_refusal_and_combine_with_role()
    {
        CallRecord[] records =
        [
            Call(true, ViolationCode.SchemaInvalid), Call(true, ViolationCode.SchemaInvalid), Call(true, ViolationCode.GuardFailed),
            Call(true, ViolationCode.StoreUnavailable), Call(false),
        ];

        var groups = CallStats.Summarize(records, ["refusal", "role"]).Groups;

        groups.ToDictionary(g => g.Key, g => g.Calls).ShouldBe(new Dictionary<string, int> { ["misuse"] = 2, ["rule"] = 1, ["system"] = 1, ["ok"] = 1 });
        groups.All(g => g.Children.Single().Key == "dev").ShouldBeTrue();
        CallStats.Summarize(records, ["nonsense"]).Groups.ShouldBeEmpty();
    }
}
