using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `links:` declarations (cardinality, sources, targets, cycles) are enforced on write through the constraint checker.
public sealed class LinkConstraintTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static string Yaml(string link) => $$$"""
        roles: [dev]
        parts: {links: {type: object, additionalProperties: {type: array, items: {type: string} } } }
        links:
          - {{{link}}}
        types:
          story:
            initial: todo
            states:
              todo:
                actions:
                  link-b: {roles: dev, do: [{command: add-link, with: {kind: rel, target: b}}]}
                  link-c: {roles: dev, do: [{command: add-link, with: {kind: rel, target: c}}]}
                  link-a: {roles: dev, do: [{command: add-link, with: {kind: rel, target: a}}]}
          task:
            initial: todo
            states:
              todo:
                actions:
                  link-a: {roles: dev, do: [{command: add-link, with: {kind: rel, target: a}}]}
                  link-b: {roles: dev, do: [{command: add-link, with: {kind: rel, target: b}}]}
        """;

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string link, params (string Id, string Type)[] items)
    {
        var r = new ProductYamlLoader(new ICommandSource[] { new LinkCommands() }).LoadCombined(Yaml(link));
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var store = new InMemoryStateStore();
        foreach (var (id, type) in items) store.Seed(new ItemSnapshot(id, "todo", new Dictionary<string, object?> { [HierarchyFields.Type] = type }, 0));
        return (EngineRig.Create(store, r.Value!.Registry, r.Value.Actions, r.Value.ToEngineOptions(new FakeClock())), store);
    }

    private static Event Ev(string id, string trigger) => new("submit", id, "dev", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "d", ["output"] = new Dictionary<string, object?>() });

    [Fact]
    public async Task Cardinality_one_refuses_a_second_target()
    {
        var (engine, _) = World("{name: rel, sources: [story], targets: [story, task], cardinality: one}", ("a", "story"), ("b", "story"), ("c", "task"));
        (await engine.Fire(Ev("a", "link-b"), Ct)).IsOk.ShouldBeTrue();
        var second = await engine.Fire(Ev("a", "link-c"), Ct);
        second.IsOk.ShouldBeFalse();
        second.Violation!.Code.ShouldBe("too-many-links-rel");
    }

    [Fact]
    public async Task Many_allows_several_targets()
    {
        var (engine, _) = World("{name: rel, sources: [story], targets: [story, task], cardinality: many}", ("a", "story"), ("b", "story"), ("c", "story"));
        (await engine.Fire(Ev("a", "link-b"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Ev("a", "link-c"), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task A_source_of_the_wrong_type_is_refused()
    {
        var (engine, _) = World("{name: rel, sources: [story], targets: [story, task]}", ("a", "task"), ("b", "story"));
        var r = await engine.Fire(Ev("a", "link-b"), Ct);
        r.Violation!.Code.ShouldBe("link-source-type");
    }

    [Fact]
    public async Task A_target_of_the_wrong_type_is_refused()
    {
        var (engine, _) = World("{name: rel, sources: [story, task], targets: [story]}", ("a", "story"), ("b", "task"));
        var r = await engine.Fire(Ev("a", "link-b"), Ct);
        r.Violation!.Code.ShouldBe("link-target-type");
    }

    [Fact]
    public async Task Cycles_false_refuses_a_closing_link_and_self_link()
    {
        var (engine, _) = World("{name: rel, sources: [story, task], targets: [story, task], cycles: false}", ("a", "story"), ("b", "story"), ("c", "task"));
        (await engine.Fire(Ev("a", "link-b"), Ct)).IsOk.ShouldBeTrue();
        var closing = await engine.Fire(Ev("b", "link-a"), Ct);
        closing.Violation!.Code.ShouldBe("link-cycle");
        (await engine.Fire(Ev("a", "link-a"), Ct)).Violation!.Code.ShouldBe("link-cycle");
    }

    [Fact]
    public async Task Cycles_allowed_by_default()
    {
        var (engine, _) = World("{name: rel, sources: [story, task], targets: [story, task]}", ("a", "story"), ("b", "story"));
        (await engine.Fire(Ev("a", "link-b"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Ev("b", "link-a"), Ct)).IsOk.ShouldBeTrue();
    }

    // ---- startup audit ----

    private sealed class CountingIndex(IItemIndex inner) : IItemIndex
    {
        public int Finds { get; private set; }

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default)
        {
            Finds++;
            return inner.Find(filter, ct);
        }
    }

    private const string AuditYaml = """
        roles: [dev]
        parts:
          links: {type: object, additionalProperties: {type: array, items: {type: string} } }
          key: {type: string, aw-unique-across: type}
        links:
          - {name: rel, sources: [story], targets: [story], cycles: false}
        types:
          story: {initial: todo, states: {todo: {} } }
          task: {initial: todo, states: {todo: {} } }
        """;

    [Fact]
    public async Task The_audit_lists_the_store_once_and_reports_link_and_unique_breaks()
    {
        var r = new ProductYamlLoader(new ICommandSource[] { new LinkCommands() }).LoadCombined(AuditYaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var store = new InMemoryStateStore();
        void Seed(string id, string type, string? key = null, params string[] targets)
        {
            var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
            if (key is not null) fields["key"] = key;
            if (targets.Length > 0) fields["links"] = new Dictionary<string, object?> { ["rel"] = targets.Cast<object?>().ToList() };
            store.Seed(new ItemSnapshot(id, "todo", fields, 0));
        }
        Seed("a", "story", null, "b");
        Seed("b", "story", null, "c");
        Seed("c", "story");
        Seed("d", "story", null, "e");
        Seed("e", "story", null, "d");
        Seed("f", "story", null, "missing");
        Seed("g", "task", null, "c");
        Seed("h", "story", null, "g");
        Seed("k1", "story", "K");
        Seed("k2", "story", "K");
        var index = new CountingIndex(store);

        var found = await Constraints.Audit(r.Value!.Constraints!, index, Ct);

        found.Select(f => $"{f.ItemId}:{f.Violation.Code}").ShouldBe(["d:link-cycle", "e:link-cycle", "g:link-source-type", "h:link-target-type", "k1:key-not-unique", "k2:key-not-unique"]);
        index.Finds.ShouldBe(1);
    }

    [Fact]
    public void A_link_predicate_on_a_plain_facet_is_invalid()
    {
        Constraints.Declare(Constraints.Make("tags", Predicates.Acyclic, true), FacetShapes.Links)!.Code.ShouldBe("invalid-constraint");
    }
}
