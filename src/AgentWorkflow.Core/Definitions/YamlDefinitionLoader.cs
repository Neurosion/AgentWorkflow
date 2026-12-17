using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Definitions;

// YAML text -> LoadedDefinition. All-or-nothing; the first problem is returned as a Violation, never thrown.
public sealed class YamlDefinitionLoader(IEnumerable<ICommandSource>? extraSources = null) : IDefinitionLoader
{
    private readonly IReadOnlyList<ICommandSource> _extra = [.. extraSources ?? []];

    public Outcome<LoadedDefinition> Load(string yaml)
    {
        try
        {
            return new Outcome<LoadedDefinition>.Ok(YamlCompiler.Compile(YamlTree.Read(yaml ?? ""), _extra));
        }
        catch (YamlLoadException e)
        {
            return Outcome<LoadedDefinition>.Fail(e.Code, e.Message);
        }
    }
}
