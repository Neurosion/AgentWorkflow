using AgentWorkflow.Core.Definitions;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

public sealed class DefinitionHistoryTests
{
    [Theory]
    [InlineData(HistoryContext.Root, "gates", "removed: an advance is an action")]
    [InlineData(HistoryContext.Root, "criteria", "removed: acceptance criteria are a part")]
    [InlineData(HistoryContext.State, "guards", "renamed to 'if'")]
    [InlineData(HistoryContext.Guard, "resume-to", "renamed to 'return-to'")]
    [InlineData(HistoryContext.Action, "min-entries", "removed: use 'iterations:")]
    [InlineData(HistoryContext.Output, "items", "renamed: 'children:")]
    [InlineData(HistoryContext.Create, "start", "removed: a root item is created by 'create:'")]
    [InlineData(HistoryContext.Create, "file-path", "removed: a root item is created by 'create:'")]
    public void Shipped_refuses_a_removed_name_with_its_message(HistoryContext context, string name, string messageStart) =>
        DefinitionHistory.Shipped.Message(context, name).ShouldNotBeNull().ShouldStartWith(messageStart);

    [Theory]
    [InlineData(HistoryContext.Create, "file-scope")]
    [InlineData(HistoryContext.Root, "types")]
    [InlineData(HistoryContext.Output, "gates")]
    [InlineData(HistoryContext.State, "rollups")]
    public void Shipped_leaves_other_names_alone(HistoryContext context, string name) =>
        DefinitionHistory.Shipped.Message(context, name).ShouldBeNull();

    [Fact]
    public void FirstRemoved_returns_the_first_refused_key_in_order() =>
        DefinitionHistory.Shipped.FirstRemoved(HistoryContext.Root, ["types", "fields", "criteria"])
            .ShouldNotBeNull().Key.ShouldBe("fields");

    [Fact]
    public void Names_lists_the_exact_root_names() =>
        DefinitionHistory.Shipped.Names(HistoryContext.Root)
            .ShouldBe(["rollups", "gates", "advances", "finding-type", "children", "fields", "criteria"]);

    [Fact]
    public void Renamed_names_are_not_reported_as_removed()
    {
        var rename = new Rename("old-k", "new-k", new PackageVersion(0, 1, 3, "0.1.3"));
        var history = new DefinitionHistory([new HistoryEntry.RenamedKey(HistoryContext.State, rename), new HistoryEntry.RenamedValue(HistoryContext.Event, rename)]);

        history.Message(HistoryContext.State, "old-k").ShouldBeNull();
        history.FirstRemoved(HistoryContext.State, ["old-k"]).ShouldBeNull();
        history.Names(HistoryContext.State).ShouldBeEmpty();
    }
}
