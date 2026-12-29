using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Every sample part reads in the form its schema shape gives it; a sample part switching form changes its note layout.
public sealed class SamplePartLayoutTests
{
    private static string Layout(string sample)
    {
        var def = ProductSamplesTests.Load(sample).Value!;
        var displays = PartLayout.Of(def.Parts!).Displays().Value!;
        return string.Join("\n", displays.OrderBy(d => d.Part.Name, StringComparer.Ordinal).Select(d => $"{d.Part.Name}={d.Form}"));
    }

    private static readonly string[] Expected =
    [
        "answer=Section",
        "base-sha=Inline",
        "baseline=Inline",
        "brief=Section",
        "category=Section",
        "commit=Section",
        "criteria=List",
        "depends-on=Inline",
        "description=Section",
        "evidence=Inline",
        "links=Inline", "merge-commit=Inline",
        "reason=Section",
        "scope=Inline",
        "signature=Inline",
        "tags=Inline",
        "technical-direction=Section",
        "test-filter=Inline",
        "test-plan=Section",
        "title=Inline",
        "use-cases=Section",
    ];

    [Fact]
    public void Sample_parts_keep_their_note_layout() =>
        Layout("agentworkflow.workflow.yaml").ShouldBe(string.Join("\n", Expected));
}
