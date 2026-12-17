using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// CommandSpec.SideEffects defaults to false, which is right for built-ins and wrong for anything that starts a process: a preview
// runs every command not marked side-effecting. A source that spawns processes must therefore set it explicitly, and the rule
// "a guard never names a side-effecting command; a preview never runs one in before/do" must hold end to end.
public class CommandSideEffectsFitnessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] SpawnMarkers = ["Process.Start(", "RunResolved(", "ProcessStartInfo"];

    private const string GitEnv = "env: [PATH, HOME, USERPROFILE, APPDATA, LOCALAPPDATA, SystemRoot, GIT_TERMINAL_PROMPT: \"0\"]";

    private const string Workflow = """
        roles: [dev]
        parts:
          title: {type: string}
          depends-on: {type: array, items: {type: string}, aw-link: depends-on}
        types:
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  finish:
                    roles: dev
                    to: done
                    if: {lease-claimed-by: true}
                    before: [BEFORE]
                    do: [lease-release, DO]
              done: {}
        links:
          - name: depends-on
            sources: [task]
            targets: [task]
            cardinality: many
            cycles: false
            inverse: required-by
            if: [IF]
        """;

    private static string Catalog(string dir, bool readOnly) => $$"""
        commands:
          make-marker:
            read-only: {{(readOnly ? "true" : "false")}}
            executable: {name: git, args: [init, -q, "{repo}/marker"]}
            {{GitEnv}}
        """;

    private static string Wf(string before, string @do, string @if) =>
        Workflow.Replace("BEFORE", before, StringComparison.Ordinal).Replace("DO", @do, StringComparison.Ordinal).Replace("IF", @if, StringComparison.Ordinal);

    private static Outcome<EngineWorld> Build(string dir, bool readOnly, string workflow)
    {
        var catalog = CatalogCommandSource.Parse(Catalog(dir, readOnly), new HostLayout(dir));
        catalog.IsOk.ShouldBeTrue(catalog.Violation?.Message);
        File.WriteAllText(Path.Combine(dir, "workflow.yaml"), workflow);
        var store = new FileStateStore(Path.Combine(dir, "items"));
        return EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(dir, "plans")), Path.Combine(dir, "workflow.yaml"), catalog: catalog.Value, workflowId: "default");
    }

    [Fact]
    public void A_command_source_that_starts_processes_sets_SideEffects_on_its_specs()
    {
        var offenders = SourceTree.CSharpFiles("AgentWorkflow.Core").Concat(SourceTree.CSharpFiles("AgentWorkflow.Application"))
            .Select(f => (File: f, Text: File.ReadAllText(f)))
            .Where(f => f.Text.Contains("new CommandSpec(", StringComparison.Ordinal))
            .Where(f => SpawnMarkers.Any(m => f.Text.Contains(m, StringComparison.Ordinal)))
            .Where(f => !f.Text.Contains("SideEffects:", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f.File));

        offenders.ShouldBeEmpty();
    }

    // A catalog command without `read-only: true` cannot be an `if` guard; marked read-only it can.
    [Fact]
    public void A_catalog_command_without_read_only_is_refused_as_an_if_guard()
    {
        var dir = Directory.CreateTempSubdirectory("aw-sidefx-if").FullName;
        try
        {
            var refused = Build(dir, readOnly: false, Wf("lease-claimed-by", "lease-release", "{command: make-marker}"));
            var allowed = Build(dir, readOnly: true, Wf("lease-claimed-by", "lease-release", "{command: make-marker}"));

            refused.IsOk.ShouldBeFalse();
            refused.Violation!.Code.ShouldBe("if-side-effects");
            refused.Violation.Message.ShouldContain("make-marker");
            allowed.IsOk.ShouldBeTrue(allowed.Violation?.Message);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // A side-effecting command in `before` and `do` loads, yet a preview of the move never runs it.
    [Fact]
    public async Task A_preview_never_runs_a_command_without_read_only_in_before_or_do()
    {
        var dir = Directory.CreateTempSubdirectory("aw-sidefx-preview").FullName;
        try
        {
            var built = Build(dir, readOnly: false, Wf("{command: make-marker}", "{command: make-marker}", "{command: deps-satisfied, inputs: {link: depends-on}}"));
            built.IsOk.ShouldBeTrue(built.Violation?.Message);
            var store = new FileStateStore(Path.Combine(dir, "items"));
            var fields = new Dictionary<string, object?>
            {
                [HierarchyFields.Type] = "task",
                [LeaseFields.ClaimedBy] = "dev-1",
                [LeaseFields.Expires] = DateTimeOffset.UtcNow.AddHours(1).ToString("O"),
            };
            (await store.Seed(new ItemSnapshot("T1", "working", fields, 0), Ct)).IsOk.ShouldBeTrue();

            var r = await built.Value!.Service.Preview("T1", "dev", "dev-1", "finish", ct: Ct);

            r.IsOk.ShouldBeTrue(r.Violation?.Message);
            r.Value!.Warnings.ShouldNotBeNull().Count(w => w.StartsWith("before-skipped: 'make-marker'", StringComparison.Ordinal)).ShouldBe(1);
            r.Value.Warnings.Count(w => w.StartsWith("do-skipped: 'make-marker'", StringComparison.Ordinal)).ShouldBe(1);
            Directory.Exists(Path.Combine(dir, "marker")).ShouldBeFalse();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
