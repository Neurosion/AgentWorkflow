using System.Reflection;

namespace AgentWorkflow.Cli;

// The agent-facing files the package carries (docs, skills), embedded at build from their single source in the repo,
// so the files `setup` writes always match the server version that wrote them. Logical names: assets/<kind>/<path>.
public interface ISetupAssets
{
    // Path under assets/docs/ or assets/skills/ -> content.
    IReadOnlyDictionary<string, string> Docs { get; }

    IReadOnlyDictionary<string, string> Skills { get; }

    // Path under assets/presets/ (the catalog, each preset workflow and the schema files) -> content. Empty by default so a test double need not carry it.
    IReadOnlyDictionary<string, string> Presets => new Dictionary<string, string>();
}

public sealed class EmbeddedSetupAssets : ISetupAssets
{
    private const string DocsPrefix = "assets/docs/";
    private const string SkillsPrefix = "assets/skills/";
    private const string PresetsPrefix = "assets/presets/";

    public EmbeddedSetupAssets()
    {
        Docs = Read(DocsPrefix);
        Skills = Read(SkillsPrefix);
        Presets = Read(PresetsPrefix);
    }

    public IReadOnlyDictionary<string, string> Docs { get; }

    public IReadOnlyDictionary<string, string> Skills { get; }

    public IReadOnlyDictionary<string, string> Presets { get; }

    private static Dictionary<string, string> Read(string prefix)
    {
        var assembly = typeof(EmbeddedSetupAssets).Assembly;
        var result = new Dictionary<string, string>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            // MSBuild's %(RecursiveDir) uses the OS separator.
            result[name[prefix.Length..].Replace('\\', '/')] = reader.ReadToEnd();
        }

        return result;
    }
}
