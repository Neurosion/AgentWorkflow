using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// Pages that state a fact once agree with the page that owns it: the release stage and which workflow `default` names.
public sealed partial class DocsAgreementTests
{
    private static readonly string[] Stages = ["alpha", "beta", "preview", "prerelease", "release candidate", "stable", "early"];

    [Fact]
    public void README_and_user_guide_state_the_same_release_stage()
    {
        var readme = StageWords(StatusProse(Read("README.md")));
        var guide = StageWords(Read("docs/user-guide.md").Split('\n').Single(l => l.Contains("supports Windows and Linux", StringComparison.Ordinal)));

        guide.ShouldNotBeEmpty();
        readme.ShouldBe(guide);
    }

    [Fact]
    public void Release_check_ignores_package_flags_and_fences()
    {
        const string Readme = "## Status\n\nBeta.\n\n```sh\ndotnet tool install --prerelease X\n```\n\n- Try it.\n\n## Contributing\nStable text.";

        StageWords(StatusProse(Readme)).ShouldBe(["beta"]);
    }

    [Fact]
    public void Review_guide_names_which_default()
    {
        var unnamed = UnnamedDefaults(Read("docs/agents/review.md"));

        unnamed.ShouldBeEmpty();
    }

    [Fact]
    public void Workflow_loop_guide_names_which_default()
    {
        var unnamed = UnnamedDefaults(Read("docs/agents/workflow-loop.md"));

        unnamed.ShouldBeEmpty();
    }

    [Fact]
    public void Workflow_loop_default_is_readable_alone()
    {
        var lines = Read("docs/agents/workflow-loop.md").ReplaceLineEndings("\n").Split('\n')
            .Where(l => DefaultMention().IsMatch(l))
            .ToList();

        lines.ShouldNotBeEmpty();
        lines.ShouldAllBe(l => l.Contains("aw setup --preset default", StringComparison.Ordinal)
            && !l.Contains("samples/", StringComparison.Ordinal));
    }

    [Fact]
    public void Workflow_loop_non_workflow_defaults_are_ignored()
    {
        var text = Read("docs/agents/workflow-loop.md");
        var lines = text.ReplaceLineEndings("\n").Split('\n')
            .Where(l => l.Contains("default parts", StringComparison.Ordinal) || l.Contains("`get_item` defaults", StringComparison.Ordinal))
            .ToList();

        lines.ShouldNotBeEmpty();
        UnnamedDefaults(string.Join('\n', lines)).ShouldBeEmpty();
    }

    [Fact]
    public void Default_check_bites_on_the_old_wording_and_skips_unrelated_default()
    {
        UnnamedDefaults("Use `ask` in the `default` workflow, one decision.").Count.ShouldBe(1);
        UnnamedDefaults("A default value applies.").ShouldBeEmpty();
        UnnamedDefaults("In the `default` preset (`aw setup --preset default`) use `ask`.").ShouldBeEmpty();
    }

    // Lines that call `default` a workflow or preset must also say preset and how it is installed (the guides ship to other projects, so no repo path).
    private static List<string> UnnamedDefaults(string text)
    {
        var unnamed = text.ReplaceLineEndings("\n").Split('\n')
            .Where(l => DefaultMention().IsMatch(l))
            .Where(l => !(l.Contains("preset", StringComparison.OrdinalIgnoreCase)
                && l.Contains("aw setup --preset default", StringComparison.Ordinal)))
            .ToList();

        return unnamed;
    }

    // Prose of the `## Status` section: outside fences, badges and the next heading.
    private static string StatusProse(string readme)
    {
        var lines = readme.ReplaceLineEndings("\n").Split('\n');
        var inStatus = false;
        var fenced = false;
        var prose = new List<string>();
        foreach (var line in lines)
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inStatus = line == "## Status";
                continue;
            }

            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }

            if (inStatus && !fenced)
            {
                prose.Add(line);
            }
        }

        return string.Join('\n', prose);
    }

    private static List<string> StageWords(string prose)
    {
        var words = Stages.Where(w => Regex.IsMatch(prose, @"(?<![\w-])" + w + @"(?![\w-])", RegexOptions.IgnoreCase)).Order().ToList();

        return words;
    }

    private static string Read(string path) => File.ReadAllText(Path.Combine(SourceTree.Root, path));

    [GeneratedRegex(@"(`default`|\bdefault) (workflow|preset)", RegexOptions.IgnoreCase)]
    private static partial Regex DefaultMention();
}
