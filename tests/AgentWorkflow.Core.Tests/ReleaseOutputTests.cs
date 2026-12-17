using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `release` takes `{}` in every state; an explicit `output:` on it is refused at load.
public sealed class ReleaseOutputTests
{
    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static ProductYamlLoader Loader() =>
        new([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()),
             new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands(), new GateCommands()],
            schemaRoot: TestSchemas.Folder(("x.json", TestSchemas.Object([], "title"))));

    private static string Yaml(string releaseBody, string stateOutput = "") => $$"""
        roles: [dev]
        types:
          t:
            initial: a
            states:
              a:
                actions:
                  go: {roles: dev, to: b}
              b:
        {{stateOutput}}
                actions:
                  release: {{releaseBody}}
        """;

    [Fact]
    public void An_explicit_output_on_release_is_a_load_error()
    {
        var r = Loader().LoadCombined(Yaml("{roles: dev, to: a, output: {schema: x.json}}"));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("release-output");
    }

    [Fact]
    public void A_release_in_a_state_with_output_still_takes_only_an_empty_object()
    {
        var r = Loader().LoadCombined(Yaml("{roles: dev, to: a}", "        output: {schema: x.json}"));

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var release = r.Value!.Actions.Single(a => a.Name == "t:b/release");
        release.If!.Select(g => g.Name).ShouldContain("output-valid");
        release.Do?.Select(s => s.Name).ShouldNotContain(OutputWriteCommands.WritePartsCommand);
    }
}
