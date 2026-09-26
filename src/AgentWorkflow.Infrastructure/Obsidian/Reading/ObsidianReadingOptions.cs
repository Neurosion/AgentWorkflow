namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

public sealed class ObsidianReadingOptions
{
    // Capabilities are exact (target, feature) pairs, so each queryable section is named.
    public IList<string> QueryableSections { get; } = [];

    // Custom relation kinds the workflow definition declares; other link-valued keys belong to other vault tooling.
    public IList<string> RelationKinds { get; } = [];

    // Notes are untrusted: YamlDotNet recurses per nesting level, so unbounded input can overflow the stack.
    public int MaxFrontmatterLength { get; set; } = 256 * 1024;

    public int MaxFrontmatterDepth { get; set; } = 32;
}
