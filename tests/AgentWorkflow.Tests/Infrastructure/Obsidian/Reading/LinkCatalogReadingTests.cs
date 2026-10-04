using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

// Links are stored once, on their source, and read back through the workflow's catalog.
public class LinkCatalogReadingTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly WorkItemId A = new("AW-US-1-T1");
    private static readonly WorkItemId B = new("AW-US-1-T2");
    private static readonly WorkItemId C = new("AW-US-1-T3");

    private readonly FakeVault _vault = new();

    private static string Task(string extra = "") => Notes.Typed("task", "backlog", extra);

    private static string Links(string key, params WorkItemId[] targets) => $"{key}: [{string.Join(", ", targets.Select(t => $"\"[[{t}]]\""))}]";

    private async Task<WorkItemView> View(WorkItemId id)
    {
        var reader = _vault.Reader();
        // Sample() configures a substitute with the definition; loading it first keeps its own substitutes out of that call.
        _ = Definition;
        var outcome = await new GetWorkItem(new ItemContextLoader(reader, HierarchyOptions.Default), Sample(), reader).RunAsync(id.Value, Ct);
        return outcome.ShouldBeOfType<Outcome<WorkItemView>.Ok>().Value;
    }

    private async Task Save(WorkItemId id, Action<WorkItem> change)
    {
        var read = (await _vault.Reader().GetAsync(id, Ct)).ShouldNotBeNull();
        change(read.Value);
        (await _vault.Writer().SaveAsync(read.Value, read.Token, Ct)).ShouldBeOfType<Outcome<ConcurrencyToken>.Ok>();
    }

    private IEnumerable<string> WrittenNotes() =>
        _vault.Writes.Select(w => Uri.UnescapeDataString(w.Uri.AbsolutePath)).Distinct();

    // TC33
    [Fact]
    public async Task Removing_a_link_edits_only_its_source_note_and_the_target_view_follows()
    {
        _vault.Add(A.Value, Task(Links("depends-on", B))).Add(B.Value, Task());
        (await View(B)).Relations.ShouldBe([new RelationView("required-by", A.Value)]);

        await Save(A, item => item.SetRelations(RelationKind.DependsOn, []));

        WrittenNotes().ShouldBe([$"/vault/notes/{A}.md"]);
        (await View(A)).Relations.ShouldBeEmpty();
        (await View(B)).Relations.ShouldBeEmpty();
    }

    // TC34
    [Fact]
    public async Task Retargeting_a_link_edits_only_its_source_note_and_the_views_follow()
    {
        _vault.Add(A.Value, Task(Links("depends-on", B))).Add(B.Value, Task()).Add(C.Value, Task());

        await Save(A, item => item.SetRelations(RelationKind.DependsOn, [C]));

        WrittenNotes().ShouldBe([$"/vault/notes/{A}.md"]);
        (await View(B)).Relations.ShouldBeEmpty();
        (await View(C)).Relations.ShouldBe([new RelationView("required-by", A.Value)]);
    }

    // TC35
    [Fact]
    public async Task A_legacy_pair_storing_both_directions_shows_the_relationship_once_in_each_view()
    {
        _vault.Add(A.Value, Task(Links("depends-on", B))).Add(B.Value, Task(Links("blocks", A)));

        (await View(A)).Relations.ShouldBe([new RelationView("depends-on", B.Value)]);
        (await View(B)).Relations.ShouldBe([new RelationView("blocks", A.Value)]);
    }

    // TC36
    [Fact]
    public async Task A_declared_link_no_code_knows_is_read_and_queryable_without_reading_config()
    {
        _vault.LinkNames.Add("cites");
        _vault.Add(A.Value, Task(Links("cites", B))).Add(B.Value, Task());
        var reader = _vault.Reader();
        var cites = new RelationKind("cites");

        var hit = await reader.QueryAsync(new RelationTo(cites, B), Ct).ToListAsync(Ct);

        _vault.Reading.RelationKinds.ShouldBeEmpty();
        hit.Select(h => h.Value.Id).ShouldBe([A]);
        hit.Single().Value.Relations.ShouldBe([new Relation(cites, B)]);
    }

    // TC38
    [Fact]
    public async Task A_link_list_under_an_undeclared_key_is_ignored()
    {
        _vault.LinkNames.Add("cites");
        _vault.Add(A.Value, Task(Links("mentions", B))).Add(B.Value, Task());
        var reader = _vault.Reader();

        (await reader.GetAsync(A, Ct)).ShouldNotBeNull().Value.Relations.ShouldBeEmpty();
        reader.Capabilities.Check(new RelationTo(new RelationKind("mentions"), B)).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotSupported);
    }

    // TC39
    [Fact]
    public async Task Reserved_keys_holding_links_are_not_relations_even_when_declared()
    {
        _vault.LinkNames.UnionWith(["parent", "status", "tags", "title"]);
        _vault.Add(A.Value, Notes.Typed("task", "backlog", $"parent: \"[[{B}]]\"\ntags: [\"[[{C}]]\"]").Replace("status: backlog", $"status: \"[[{C}]]\""));
        _vault.Add(B.Value, Task());

        var read = (await _vault.Reader().GetAsync(A, Ct)).ShouldNotBeNull().Value;

        read.Relations.ShouldBeEmpty();
        read.Parent.ShouldBe(B);
    }
}
