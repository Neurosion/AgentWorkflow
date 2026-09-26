using AgentWorkflow.Domain.Scoping;
using Microsoft.Extensions.FileSystemGlobbing;

namespace AgentWorkflow.Infrastructure.Scoping;

public sealed class GlobMatcher : IGlobMatcher
{
    public bool IsMatch(IReadOnlyList<string> globs, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(globs);
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddIncludePatterns(globs);
        return matcher.Match(relativePath).HasMatches;
    }
}
