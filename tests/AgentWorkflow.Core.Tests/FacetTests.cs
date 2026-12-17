using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Facets.cs / LogFacet.cs: typed views over Fields; a Fields facet write lowers to SetField.
public sealed class FacetTests
{
    private static ItemSnapshot Item(params (string Key, object? Value)[] fields) =>
        new("a", "todo", fields.ToDictionary(f => f.Key, f => f.Value), 1);

    [Fact]
    public void Absent_key_reads_as_empty()
    {
        var log = Item().Read<TransitionLog>();
        log.IsOk.ShouldBeTrue();
        log.Value!.Entries.ShouldBeEmpty();
    }

    [Fact]
    public void Set_lowers_to_SetField_and_round_trips()
    {
        var log = TransitionLog.Empty.Append(new LogEntry("start", "todo", "doing", "dev", 5, true, "dev-7", "review"));
        var op = Facets.Set(log).ShouldBeOfType<SetField>();
        op.Name.ShouldBe("log");

        var read = Item(("log", op.Value)).Read<TransitionLog>();
        read.IsOk.ShouldBeTrue();
        read.Value!.Entries.ShouldBe(log.Entries);
    }

    [Fact]
    public void Counts_entries_and_finds_origin()
    {
        var log = TransitionLog.Empty
            .Append(new LogEntry("a", "todo", "review", "dev", 1))
            .Append(new LogEntry("b", "review", "todo", "rev", 2))
            .Append(new LogEntry("a", "todo", "review", "dev", 3));
        log.Entered("review").ShouldBe(2);
        log.Origin().ShouldBe("todo");
        TransitionLog.Empty.Origin().ShouldBeNull();
    }

    [Theory]
    [InlineData("not a list")]
    public void Malformed_value_is_a_violation(object tree)
    {
        var read = Item(("log", tree)).Read<TransitionLog>();
        read.IsOk.ShouldBeFalse();
        read.Violation!.Code.ShouldBe("invalid-facet");
    }

    [Fact]
    public void Malformed_entry_is_a_violation()
    {
        var read = Item(("log", new List<object?> { new Dictionary<string, object?> { ["action"] = "x" } })).Read<TransitionLog>();
        read.Violation!.Code.ShouldBe("invalid-facet");
    }
}
