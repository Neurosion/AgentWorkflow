namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Link names the workflows declare: the only non-built-in frontmatter lists the store reads as relations.
public interface ILinkNames
{
    IReadOnlySet<string> Names { get; }
}
