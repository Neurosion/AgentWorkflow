using Microsoft.Extensions.Configuration;

namespace AgentWorkflow.Cli;

// How the aw command starts the MCP server: run for the agents' own server, and the entries setup writes.
// Run:Server:Command/Args override the default (a published binary, a local build).
public sealed record McpLaunch(string Command, IReadOnlyList<string> Args)
{
    public const string PackageId = "AgentWorkflow.Mcp";
    public const string CommandKey = "Run:Server:Command";
    public const string ArgsKey = "Run:Server:Args";

    // The package fetched by dnx; `--prerelease` because the server ships as a prerelease. Args stop before dnx's `--`.
    public static McpLaunch Dnx(string? source = null) => new("dotnet",
    [
        "dnx", PackageId, "--prerelease",
        .. string.IsNullOrWhiteSpace(source) ? Array.Empty<string>() : ["--add-source", source],
        "--yes",
    ]);

    // Under dnx a bare `--` ends dnx's own options before the server's.
    // `source` is an extra NuGet feed for the default dnx launch; an override replaces the launch, so it ignores the feed.
    public static McpLaunch From(IConfiguration config, string? source = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config[CommandKey] is { Length: > 0 } command)
        {
            return new McpLaunch(command, config.GetSection(ArgsKey).Get<string[]>() ?? []);
        }

        var dnx = Dnx(source);
        return dnx with { Args = [.. dnx.Args, "--"] };
    }
}
