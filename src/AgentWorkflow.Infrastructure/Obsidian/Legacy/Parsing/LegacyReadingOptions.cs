namespace AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;

// Legacy notes (no `type`) predate typed items; these map them onto definition types.
public sealed class LegacyReadingOptions
{
    // First match wins; ids matching none are undeclared-type.
    public IList<TypeByIdPattern> TypeByIdPattern { get; } = [];

    // Type of `## Tasks` bullets.
    public string TaskType { get; set; } = "task";

    // Type of `## Flags` bullets; `F-N` becomes `<parent>-<FlagIdSuffix><N>`.
    public string FlagType { get; set; } = "flag";

    public string FlagIdSuffix { get; set; } = "F";
}

public sealed class TypeByIdPattern
{
    public string Pattern { get; set; } = "";

    public string Type { get; set; } = "";
}
