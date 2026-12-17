using AgentWorkflow.Application.Tools;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Composition;

public static class ToolProfiles
{
    public const string ProfileKey = "Server:Profile";

    // Absent = agent; an unrecognised value stops startup rather than silently serving the wrong surface.
    public static ToolProfile Parse(string? value) =>
        string.IsNullOrWhiteSpace(value) ? ToolProfile.Agent
        : Enum.GetValues<ToolProfile>().Cast<ToolProfile?>().FirstOrDefault(p => string.Equals(p.ToString(), value.Trim(), StringComparison.OrdinalIgnoreCase)) is { } profile ? profile
        : throw new OptionsValidationException(
            nameof(ToolProfile), typeof(ToolProfile),
            [$"{ProfileKey} must be one of {string.Join(", ", Enum.GetNames<ToolProfile>().Select(n => n.ToLowerInvariant()))}; got '{value}'."]);
}
