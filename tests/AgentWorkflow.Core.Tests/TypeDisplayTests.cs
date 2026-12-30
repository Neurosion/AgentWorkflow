using AgentWorkflow.Core.Commands;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `display:` on a type is the name people read; the loader checks it and carries it in `TypeDisplayNames`.
public sealed class TypeDisplayTests
{
    private static string Doc(string display) => $$"""
        roles: [dev]
        types:
          spike:
            {{display}}
            initial: todo
            states:
              todo:
                actions:
                  go: {roles: dev, to: done}
              done: {}
          task:
            initial: todo
            states:
              todo:
                actions:
                  go: {roles: dev, to: done}
              done: {}
        """;

    private static ProductYamlLoader Loader() => new([new LeaseCommands(new SystemClock())]);

    [Fact]
    public void A_display_name_is_read_for_the_type_that_declares_it_only()
    {
        var result = Loader().LoadCombined(Doc("display: Research (spike)"));

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.TypeDisplayNames.ShouldBe(new Dictionary<string, string> { ["spike"] = "Research (spike)" });
    }

    [Theory]
    [InlineData("\"  \"", "is blank")]
    [InlineData("[a]", "expected text")]
    public void A_bad_display_name_is_refused_at_the_types_display_key(string value, string problem)
    {
        var result = Loader().LoadCombined(Doc($"display: {value}"));

        result.IsOk.ShouldBeFalse();
        result.Violation!.Code.ShouldBe("invalid-value");
        result.Violation.Message.ShouldStartWith("types.spike.display: ");
        result.Violation.Message.ShouldEndWith(problem);
    }
}
