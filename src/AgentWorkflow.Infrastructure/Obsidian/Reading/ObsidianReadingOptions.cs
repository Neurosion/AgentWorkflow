namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

public sealed class ObsidianReadingOptions
{
    // Capabilities are exact (target, feature) pairs, so each queryable section is named.
    public IList<string> QueryableSections { get; } = [];
}
