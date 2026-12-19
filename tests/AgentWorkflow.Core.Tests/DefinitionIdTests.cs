using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The root `id` key is the workflow's display name; the loaded definition carries it so exports can show it.
public sealed class DefinitionIdTests
{
    private const string Body = """
        roles: [dev]
        types:
          task:
            initial: todo
            states:
              todo:
                actions:
                  finish: {roles: dev, to: done}
              done: {}
        """;

    private static ProductYamlLoader Loader() => new([]);

    [Fact]
    public void Id_written_in_the_file_is_carried_on_the_loaded_definition()
    {
        var result = Loader().LoadCombined("id: Kanban (Reviewed)\n" + Body);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.Id.ShouldBe("Kanban (Reviewed)");
    }

    [Fact]
    public void Missing_id_is_null_on_the_loaded_definition()
    {
        var result = Loader().LoadCombined(Body);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.Id.ShouldBeNull();
    }

    [Theory]
    [InlineData("id: \"\"")]
    [InlineData("id: [a, b]")]
    [InlineData("id: {a: b}")]
    public void Blank_or_non_string_id_is_refused_without_a_crash(string idLine)
    {
        var result = Loader().LoadCombined(idLine + "\n" + Body);

        result.IsOk.ShouldBeFalse();
        result.Violation!.Code.ShouldBe("invalid-value");
        result.Violation.Message.ShouldStartWith("id");
    }
}
