using AgentWorkflow.Core.Tests;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using Shouldly;

namespace AgentWorkflow.Tests.Workflows.RoleMatrix;

// A role gate that differs between the definition and the engine must be reported with type, state, trigger and role. The expectation is
// derived from a mutated copy of the loaded definition (one role removed or added on the first submit action that names two or more roles);
// the engine runs the unchanged sample. The target comes from the definition, so the test holds for any sample.
public sealed class RoleMatrixMutationTests
{
    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");

    private sealed record Target(int Index, ActionDefinition Action);

    private static string Path_(string file) => Path.Combine(Samples, file);

    private static CombinedDefinition Load(string file)
    {
        var catalog = SampleRepo.Catalog();
        return EngineWorld.Load(Path_(file), catalog: catalog).Value!;
    }

    private static bool IsSubmit(ActionDefinition a) => a.Type is not null && a.On.Name == "submit" && a.On.Data is { } d && d.ContainsKey("trigger");

    private static string TriggerOf(ActionDefinition a) => (string)a.On.Data!["trigger"]!;

    // Roles of the other actions that answer the same (type, state, trigger): a role they name stays named when this action drops it.
    private static HashSet<string> Others(CombinedDefinition def, ActionDefinition self) =>
        [.. def.Actions.Where(a => !ReferenceEquals(a, self) && IsSubmit(a) && a.Type == self.Type && a.From == self.From && TriggerOf(a) == TriggerOf(self)).SelectMany(a => a.Roles)];

    // The first submit action of a type that names two or more roles besides `system`, one of them named by no other action of its cell.
    private static Target? FirstGate(CombinedDefinition def) =>
        def.Actions.Select((a, i) => new Target(i, a)).FirstOrDefault(t =>
            IsSubmit(t.Action) && t.Action.Roles.Count(r => r != "system") >= 2 && t.Action.Roles.Any(r => r != "system" && !Others(def, t.Action).Contains(r)));

    private static CombinedDefinition With(CombinedDefinition def, Target target, IReadOnlyList<string> roles) =>
        def with { Actions = [.. def.Actions.Select((a, i) => i == target.Index ? a with { Roles = roles } : a)] };

    // A role the definition names elsewhere but not on the gate's cell: the one a mutation can add.
    private static string? AddableRole(CombinedDefinition def, ActionDefinition gate) =>
        def.Actions.SelectMany(a => a.Roles).Where(r => r != "system" && !gate.Roles.Contains(r) && !Others(def, gate).Contains(r)).Order().FirstOrDefault();

    // The two smallest samples that have a gate to remove from and a role to add: the matrix runs an engine per cell, so a large sample takes minutes.
    public static TheoryData<string> Samples_ => [.. Directory.GetFiles(Samples, "*.workflow.yaml").Select(f => Path.GetFileName(f)!).Order()
        .Select(f => (File: f, Def: Load(f)))
        .Where(x => FirstGate(x.Def) is { } g && AddableRole(x.Def, g.Action) is not null)
        .OrderBy(x => RoleMatrix.Cases(x.Def).Count).Take(2).Select(x => x.File)];

    [Fact]
    public void The_mutation_subset_is_the_two_named_samples() =>
        Samples_.Select(d => d.Data).ShouldBe(["agentworkflow.dogfood.workflow.yaml", "agentworkflow.workflow.yaml"]);

    [Fact]
    public void At_least_two_samples_have_a_gate_to_mutate() => Samples_.Count.ShouldBe(2);

    [Theory]
    [MemberData(nameof(Samples_))]
    public async Task A_role_the_definition_drops_is_reported_with_type_state_trigger_and_role(string file)
    {
        var def = Load(file);
        var target = FirstGate(def)!;
        var removed = target.Action.Roles.First(r => r != "system" && !Others(def, target.Action).Contains(r));
        var mutated = With(def, target, [.. target.Action.Roles.Where(r => r != removed)]);

        var problems = await RoleMatrix.VerifyAsync(mutated, Path_(file), TestContext.Current.CancellationToken);

        var trigger = TriggerOf(target.Action);
        problems.ShouldContain(p => p.Contains($"{target.Action.Type}/{target.Action.From}/{trigger}/{removed}"));
    }

    [Theory]
    [MemberData(nameof(Samples_))]
    public async Task A_role_the_definition_adds_is_reported_with_type_state_trigger_and_role(string file)
    {
        var def = Load(file);
        var target = FirstGate(def)!;
        var added = AddableRole(def, target.Action)!;
        var mutated = With(def, target, [.. target.Action.Roles, added]);

        var problems = await RoleMatrix.VerifyAsync(mutated, Path_(file), TestContext.Current.CancellationToken);

        var trigger = TriggerOf(target.Action);
        problems.ShouldContain(p => p.Contains($"{target.Action.Type}/{target.Action.From}/{trigger}/{added}"));
    }
}
