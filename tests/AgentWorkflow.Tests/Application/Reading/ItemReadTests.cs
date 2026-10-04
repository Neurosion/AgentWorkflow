using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Tests.Application.Context;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Reading;

public class ItemReadTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly InMemoryReader _reader = new();

    private ItemContextLoader Loader => new(_reader, HierarchyOptions.Default);

    private static T Ok<T>(Outcome<T> outcome) => outcome.ShouldBeOfType<Outcome<T>.Ok>().Value;

    // TP-82
    [Fact]
    public async Task Work_item_carries_type_parent_children_and_reconcile_by_severity()
    {
        _reader.Add(
            Item("S1", state: "in-progress"),
            Item("S1-T1", "task", "bogus", parent: "S1", relations: [DependsOn("S1-T0"), new(RelationKind.Child, new("S1-T1-R1"))]),
            Item("S1-T1-R1", "finding", "open", parent: "S1-T1"),
            Item("S1-T1-R1-F1", "flag", "open", parent: "S1-T1-R1"));
        _reader.Reports[new("S1-T1")] = new ReconcileReport([], [new(ViolationCode.LegacyFormat, "Legacy layout.", "S1-T1")]);

        var view = Ok(await new GetWorkItem(Loader, Sample(), _reader).RunAsync("S1-T1", Ct));

        view.Type.ShouldBe("task");
        view.Parent.ShouldBe("S1");
        view.Children.ShouldBe([new ChildView("S1-T1-R1", "finding", "open")]);
        view.Relations.ShouldBe([new RelationView("depends-on", "S1-T0")]);
        view.Reconcile.Blocking.Select(v => v.Code).ShouldContain("undeclared-state");
        view.Reconcile.Warnings.Select(v => v.Code).ShouldContain("legacy-format");
    }

    // TC32
    [Fact]
    public async Task A_link_shows_under_its_name_on_the_source_and_under_the_inverse_name_on_the_target()
    {
        _reader.Add(Item("S1", state: "in-progress"), Item("S1-T1", "task", parent: "S1", relations: [DependsOn("S1-T2")]), Item("S1-T2", "task", parent: "S1"));
        var get = new GetWorkItem(Loader, Sample(), _reader);

        Ok(await get.RunAsync("S1-T1", Ct)).Relations.ShouldBe([new RelationView("depends-on", "S1-T2")]);
        Ok(await get.RunAsync("S1-T2", Ct)).Relations.ShouldBe([new RelationView("required-by", "S1-T1")]);
    }

    [Fact]
    public async Task Clean_item_has_an_empty_reconcile()
    {
        _reader.Add(Item("S1"));

        var view = Ok(await new GetWorkItem(Loader, Sample(), _reader).RunAsync("S1", Ct));

        view.Reconcile.Blocking.ShouldBeEmpty();
        view.Reconcile.Warnings.ShouldBeEmpty();
        view.Children.ShouldBeEmpty();
    }

    [Fact]
    public async Task Missing_or_blank_id_fails()
    {
        var get = new GetWorkItem(Loader, Sample(), _reader);

        (await get.RunAsync("NOPE", Ct)).ShouldBeOfType<Outcome<WorkItemView>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotFound);
        (await get.RunAsync(" ", Ct)).ShouldBeOfType<Outcome<WorkItemView>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-83
    [Fact]
    public async Task Derived_state_returns_rule_names_from_the_definition()
    {
        _reader.Add(
            Item("S1", state: "in-review"),
            Item("S1-CR1", "code-review", "passed", parent: "S1"),
            Item("S1-SR1", "security-review", "passed", parent: "S1"),
            Item("S2", state: "in-review"),
            Item("S2-CR1", "code-review", "changes-requested", parent: "S2"),
            Item("S2-SR1", "security-review", "pending", parent: "S2"));

        var derive = new GetDerivedState(Loader, Sample(), TimeProvider.System);

        var reviewed = Ok(await derive.RunAsync("S1", Ct));
        reviewed.Id.ShouldBe("S1");
        reviewed.State.ShouldBe("in-review");
        reviewed.Derived.ShouldBe(["reviewed"]);
        reviewed.Status.ShouldBe("reviewed");
        Ok(await derive.RunAsync("S2", Ct)).Derived.ShouldBe(["needs-revision"]);
    }

    // Leaf obsolete is human-only: stage roles are not offered it, a human is.
    [Theory]
    [InlineData("dev", "actor-1", new[] { "submitted", "submitted-light", "ask" })]
    [InlineData("qa", "actor-1", new string[0])]
    [InlineData("human", "actor-1", new[] { "obsoleted" })]
    [InlineData("dev", "someone-else", new string[0])]
    public async Task Permitted_actions_are_the_session_roles_triggers_from_the_items_state(string role, string leaseOwner, string[] triggers)
    {
        var lease = new Lease(new ActorId(leaseOwner), Now.AddHours(1));
        _reader.Add(Item("S1", state: "in-progress"), Item("S1-T1", "task", "backlog", parent: "S1", lease: lease));

        var view = Ok(await new ListPermittedActions(Loader, Sample(), ActorSession(role), new FakeTimeProvider(Now)).RunAsync("S1-T1", Ct));

        view.Role.ShouldBe(role);
        view.State.ShouldBe("backlog");
        view.Triggers.ShouldBe(triggers, ignoreOrder: true);
    }
}
