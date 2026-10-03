using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Process rules live in the definition: Domain and Application name no sample type, state or trigger,
// and Domain takes no package (expressions come in through IValueExpression).
public partial class ProcessNeutralityFitnessTests
{
    private const string Domain = "AgentWorkflow.Domain";
    private const string Application = "AgentWorkflow.Application";

    [Fact]
    public void Domain_references_no_package()
    {
        XDocument.Load(Path.Combine(SourceTree.ProjectDir(Domain), $"{Domain}.csproj"))
            .Descendants("PackageReference").ShouldBeEmpty();
        Assembly.Load(Domain).GetReferencedAssemblies().Select(a => a.Name!)
            .ShouldAllBe(n => n == "System" || n.StartsWith("System.") || n == "netstandard" || n == "mscorlib");
    }

    [Theory]
    [InlineData(Domain)]
    [InlineData(Application)]
    public void Source_names_no_sample_process_value(string project)
    {
        var def = WorkflowYaml.Definition;
        // Engine-owned names: the three triggers and the `resolved` submit field.
        var reserved = new[] { WorkflowTriggers.Ask.Value, WorkflowTriggers.Answer.Value, WorkflowTriggers.Claim.Value, OutputKeys.Resolved };
        var sample = def.Types.Select(t => t.Name.Value)
            .Concat(def.Types.SelectMany(t => t.States).Select(s => s.Name.Value))
            .Concat(def.Types.SelectMany(t => t.Transitions).Select(t => t.Trigger.Value))
            .Except(reserved)
            .ToHashSet(StringComparer.Ordinal);

        var named = SourceTree.CSharpFiles(project)
            .SelectMany(f => Literal().Matches(File.ReadAllText(f)).Select(m => (File: Path.GetFileName(f), m.Groups[1].Value)))
            .Where(x => sample.Contains(x.Value))
            .Select(x => $"{x.File}: \"{x.Value}\"");

        named.ShouldBeEmpty();
    }

    [GeneratedRegex("\"([^\"\\\\]*)\"")]
    private static partial Regex Literal();
}
