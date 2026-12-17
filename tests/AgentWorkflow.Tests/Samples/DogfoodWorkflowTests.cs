using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using AgentWorkflow.Core.Tests;
using AgentWorkflow.Cli;
using AgentWorkflow.Stores.FileSystem;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// This repo serves its own copy of the sample so its items keep the AGENTWF- prefixes; the copy must not drift.
public class DogfoodWorkflowTests
{
    private const string NotePrefix = "# This repo serves this file";

    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");

    private static string Copy() => File.ReadAllText(Path.Combine(Samples, "agentworkflow.dogfood.workflow.yaml"));

    [Fact]
    public void The_copy_is_the_sample_with_the_AGENTWF_prefixes()
    {
        var sample = File.ReadAllText(Path.Combine(Samples, "agentworkflow.workflow.yaml"));
        var expected = sample
            .Replace("id-prefix: PROJ-IMPR-,", "id-prefix: AGENTWF-IMPR-,", StringComparison.Ordinal)
            .Replace("id-prefix: PROJ-SPIKE-,", "id-prefix: AGENTWF-SPIKE-,", StringComparison.Ordinal)
            .Replace("id-prefix: PROJ-,", "id-prefix: AGENTWF-US-,", StringComparison.Ordinal)
            .ReplaceLineEndings().Split('\n');
        var actual = Copy().ReplaceLineEndings().Split('\n')
            .Where(l => !l.StartsWith(NotePrefix, StringComparison.Ordinal)).ToArray();

        var result = actual;

        result.ShouldBe(expected, "samples/agentworkflow.dogfood.workflow.yaml drifted from samples/agentworkflow.workflow.yaml. Regenerate: pwsh scripts/new-dogfood-workflow.ps1");
    }

    [Fact]
    public void The_copy_names_AGENTWF_story_spike_and_improvement_prefixes()
    {
        var scan = IdPrefix.Read(Copy());

        var result = scan;

        result.Unset.ShouldBe(0);
        result.Set.ShouldBe(["AGENTWF-US-", "AGENTWF-SPIKE-", "AGENTWF-IMPR-"], ignoreOrder: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The quick path is workflow data: no source file names its states or moves.
    [Fact]
    public void No_source_file_names_a_quick_fix_state_or_move()
    {
        string[] names = ["fit-review", "quick-ready", "quick-fix-filed", "quick-landed", "risk-raised", "escalated-to-story", "escalated-to-card"];
        var src = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "src");

        var named = Directory.EnumerateDirectories(src)
            .SelectMany(p => AgentWorkflow.Tests.Architecture.SourceTree.CSharpFiles(Path.GetFileName(p)))
            .Where(f => names.Any(File.ReadAllText(f).Contains))
            .ToList();

        named.ShouldBeEmpty();
    }

    private sealed record Held(string Id, string Type, string State, string[]? Scope, string Actor = "a");

    // The hook's check (and check_file_scope) over the sample workflow, for one actor holding the given leases.
    private static async Task WithLeases(string role, Held[] leases, Func<EngineFileScopeFlow, Task> check)
    {
        var dir = Directory.CreateTempSubdirectory("aw-quick-scope").FullName;
        try
        {
            var store = new FileStateStore(dir);
            var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(dir, "plans")),
                Path.Combine(Samples, "agentworkflow.workflow.yaml"), catalog: SampleRepo.Catalog());
            built.IsOk.ShouldBeTrue(built.Violation?.Message);
            var world = built.Value!;
            foreach (var lease in leases)
            {
                var fields = new Dictionary<string, object?>
                {
                    [HierarchyFields.Type] = lease.Type,
                    ["title"] = lease.Id,
                    [LeaseFields.ClaimedBy] = lease.Actor,
                    [LeaseFields.Expires] = "2099-01-01T00:00:00Z",
                };
                if (lease.Scope is not null) fields["scope"] = lease.Scope.Cast<object?>().ToList();
                (await store.Seed(new ItemSnapshot(lease.Id, lease.State, fields, 0), Ct)).IsOk.ShouldBeTrue();
            }

            var session = Substitute.For<IActorContext>();
            session.Actor.Returns(new Actor(new ActorId("a"), new RoleName(role)));
            await check(new EngineFileScopeFlow(store, world.Index, world.Reads, session, world.Clock));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    public static TheoryData<string, string> ScopedStoryStages => new()
    {
        { "dev", "quick-ready" },
        { "dev", "merging" },
        { "business-analyst", "backlog" },
        { "spec-reviewer", "definition-review" },
        { "architect", "defined" },
        { "spec-reviewer", "design-review" },
        { "qa", "architected" },
        { "spec-reviewer", "plan-review" },
    };

    // A story that carries a scope holds its lease holder to it, on the quick path and after an escalation.
    [Theory]
    [MemberData(nameof(ScopedStoryStages))]
    public Task A_story_lease_allows_edits_inside_its_scope_only(string role, string state) =>
        WithLeases(role, [new("S-1", "story", state, ["src/A/**"])], async flow =>
        {
            (await flow.RunForClaimAsync("src/A/x.cs", Ct)).IsOk.ShouldBeTrue();
            var outside = await flow.RunForClaimAsync("src/B/x.cs", Ct);
            outside.Violation!.Code.ShouldBe("out-of-scope");
            outside.Violation.Message.ShouldContain("src/B/x.cs");
        });

    [Theory]
    [InlineData("quick-ready")]
    [InlineData("merging")]
    public Task A_story_and_a_task_lease_together_are_ambiguous_until_the_item_is_named(string state) =>
        WithLeases("dev", [new("S-1", "story", state, ["src/A/**"]), new("T-1", "task", "backlog", ["src/T/**"])], async flow =>
        {
            foreach (var path in new[] { "src/A/x.cs", "src/T/x.cs", "src/B/x.cs" })
            {
                var refused = await flow.RunForClaimAsync(path, Ct);
                refused.Violation!.Code.ShouldBe("no-file-scope");
                refused.Violation.Message.ShouldContain("S-1");
                refused.Violation.Message.ShouldContain("T-1");
                refused.Violation.Message.ShouldContain("the claim is ambiguous");
            }

            (await flow.RunAsync("S-1", "src/A/x.cs", Ct)).IsOk.ShouldBeTrue();
            (await flow.RunAsync("S-1", "src/T/x.cs", Ct)).Violation!.Code.ShouldBe("out-of-scope");
        });

    [Fact]
    public Task A_finding_lease_does_not_make_the_story_scope_ambiguous() =>
        WithLeases("dev", [new("S-1", "story", "quick-ready", ["src/A/**"]), new("F-1", "finding", "open", null)], async flow =>
        {
            (await flow.RunForClaimAsync("src/A/x.cs", Ct)).IsOk.ShouldBeTrue();
            (await flow.RunForClaimAsync("src/B/x.cs", Ct)).Violation!.Code.ShouldBe("out-of-scope");
        });

    [Fact]
    public Task A_finding_lease_alone_declares_no_scope() =>
        WithLeases("dev", [new("F-1", "finding", "open", null)], async flow =>
        {
            var refused = await flow.RunForClaimAsync("src/A/x.cs", Ct);
            refused.Violation!.Code.ShouldBe("no-file-scope");
            refused.Violation.Message.ShouldContain("holds no live lease on a file-scoped item");
        });
}
