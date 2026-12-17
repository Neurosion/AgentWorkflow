using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Guards and commands run under the planning overlay, where every listed item enters the plan read set (AGENTWF-US-234).
// An item named by id is read with ItemLookup.Fetch; a full listing stays only where a set is the answer.
public partial class GuardReadFitnessTests
{
    // `related` finds items that link to this one; links live on the source, so only a listing answers it.
    private static readonly string[] Allowed = ["EffectCommands.cs"];

    [GeneratedRegex(@"Find\(new ItemFilter\(\)")]
    private static partial Regex FullListing();

    [Fact]
    public void Commands_list_the_whole_store_only_where_a_set_is_needed()
    {
        var dir = Path.Combine(SourceTree.ProjectDir("AgentWorkflow.Core"), "Commands");
        var offenders = Directory.EnumerateFiles(dir, "*.cs")
            .Where(f => FullListing().IsMatch(File.ReadAllText(f)))
            .Select(Path.GetFileName)
            .Except(Allowed);

        offenders.ShouldBeEmpty();
    }
}
