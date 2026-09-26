using System.Reflection;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;

namespace AgentWorkflow.Tests.Domain.WorkItems;

public class WorkItemCreateTests
{
    private static readonly ItemTypeName Task = new("task");
    private static readonly WorkItemId ChildId = new("AGENTWF-US-001-T1");
    private static readonly Origin Origin = new(new OperationId("op-1"), new StateName("architected"));
    private static readonly FileScope Scope = new(["src/**"]);
    private static readonly Relation[] Relations = [new(RelationKind.DependsOn, new WorkItemId("AGENTWF-US-001-T0"))];
    private static readonly KeyValuePair<SectionName, string>[] Sections = [new(new SectionName("Description"), "do it")];

    private static Outcome<WorkItem> Create(IEnumerable<Relation> relations) =>
        WorkItem.Create(ChildId, Task, "Scaffold", Given.Backlog, Given.ItemId, Origin, Scope, relations, Sections);

    private static WorkItem CreateChild() => Create(Relations).ShouldBeOfType<Outcome<WorkItem>.Ok>().Value;

    [Fact]
    public void Create_records_one_Created_change_holding_the_whole_note()
    {
        var item = CreateChild();

        item.PendingChanges.ShouldBe(
            [new Created(Task, "Scaffold", Given.Backlog, Given.ItemId, Origin, Scope, [.. Relations], [.. Sections])]);
        item.Transitions.ShouldBeEmpty();
    }

    [Fact]
    public void Create_sets_fields()
    {
        var item = CreateChild();

        item.Id.ShouldBe(ChildId);
        item.Type.ShouldBe(Task);
        item.Title.ShouldBe("Scaffold");
        item.State.ShouldBe(Given.Backlog);
        item.Parent.ShouldBe(Given.ItemId);
        item.Origin.ShouldBe(Origin);
        item.Scope.ShouldBe(Scope);
        item.Relations.ShouldBe(Relations);
        item.Sections.ShouldBe(Sections, ignoreOrder: true);
        item.Lease.ShouldBeNull();
    }

    // Hierarchy comes from the Parent argument only; references are derived from prose.
    [Theory]
    [InlineData("parent")]
    [InlineData("child")]
    [InlineData("references")]
    public void Create_rejects_unsettable_relation_kinds(string kind) =>
        Create([.. Relations, new Relation(new RelationKind(kind), new WorkItemId("P-1"))])
            .ShouldBeOfType<Outcome<WorkItem>.Failed>().Violations.Single().Code.ShouldBe(ViolationCode.Rejected);

    [Fact]
    public void Create_reports_each_unsettable_kind_once() =>
        Create([
                new Relation(RelationKind.Parent, new WorkItemId("P-1")),
                new Relation(RelationKind.Parent, new WorkItemId("P-2")),
                new Relation(RelationKind.References, new WorkItemId("R-1")),
            ])
            .ShouldBeOfType<Outcome<WorkItem>.Failed>().Violations.Select(v => v.Target)
            .ShouldBe([RelationKind.Parent.Value, RelationKind.References.Value]);

    [Fact]
    public void Create_dedupes_relations()
    {
        var item = Create([.. Relations, .. Relations]).ShouldBeOfType<Outcome<WorkItem>.Ok>().Value;

        item.Relations.ShouldBe(Relations);
        item.PendingChanges.OfType<Created>().Single().Relations.ShouldBe(Relations);
    }

    [Fact]
    public void Top_level_item_has_no_parent_or_origin()
    {
        var item = WorkItem.Create(Given.ItemId, Given.Story, "Build it", Given.Backlog, null, null, FileScope.Empty, [], [])
            .ShouldBeOfType<Outcome<WorkItem>.Ok>().Value;

        item.Parent.ShouldBeNull();
        item.Origin.ShouldBeNull();
        item.PendingChanges.ShouldBe([new Created(Given.Story, "Build it", Given.Backlog, null, null, FileScope.Empty, [], [])]);
    }

    [Fact]
    public void Reconstituted_item_defaults_to_empty_scope_and_no_parent()
    {
        var item = Given.Item();

        item.Type.ShouldBe(Given.Story);
        item.Scope.ShouldBe(FileScope.Empty);
        item.Parent.ShouldBeNull();
        item.Origin.ShouldBeNull();
    }

    [Theory]
    [InlineData(nameof(WorkItem.Type))]
    [InlineData(nameof(WorkItem.Parent))]
    public void Type_and_parent_have_no_setter(string property) =>
        typeof(WorkItem).GetProperty(property)!.SetMethod.ShouldBeNull();

    [Fact]
    public void No_command_changes_type_or_parent() =>
        typeof(WorkItem).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Where(m => m.Name.Contains("Type") || m.Name.Contains("Parent")
                || m.GetParameters().Any(p => p.ParameterType == typeof(ItemTypeName)))
            .ShouldBeEmpty();

    [Fact]
    public void SetScope_replaces_scope_with_one_change()
    {
        var item = Given.Item();
        var scope = new FileScope(["docs/**"]);

        item.SetScope(scope);

        item.Scope.ShouldBe(scope);
        item.PendingChanges.ShouldBe([new ScopeSet(scope)]);
    }

    [Fact]
    public void Retitle_sets_title_with_one_change()
    {
        var item = Given.Item();

        item.Retitle("Renamed").ShouldBe(Outcome.Ok("Renamed"));

        item.Title.ShouldBe("Renamed");
        item.PendingChanges.ShouldBe([new TitleSet("Renamed")]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void Retitle_blank_fails_with_zero_changes(string? title)
    {
        var item = Given.Item();

        item.Retitle(title).ShouldBeOfType<Outcome<string>.Failed>().Violations.Single().Code.ShouldBe(ViolationCode.Rejected);
        item.Title.ShouldBe("Build it");
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Origin_requires_op_and_stage()
    {
        Should.Throw<ArgumentNullException>(() => new Origin(null!, Given.Backlog));
        Should.Throw<ArgumentNullException>(() => new Origin(new OperationId("op-1"), null!));
    }
}
