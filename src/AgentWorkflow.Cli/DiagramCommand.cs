using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Application.Flows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentWorkflow.Cli;

// `diagram --file <workflow.yaml> [--type <type>] [--detail summary|full] [--layout grouped|split] [--commands <catalog.yaml>] [--repo-root <abs path>]`: loads the definition as the server does
// and prints a Mermaid stateDiagram-v2 in a markdown fence, for Obsidian, GitHub or any Mermaid viewer. Default: one diagram with a group per item type,
// summary detail (state-changing moves only). --detail full adds every rule; --layout split prints one diagram per type.
// Needs no vault, token or env. Exit 0 drawn, 1 invalid, unreadable or unknown type.
public static class DiagramCommand
{
    public const string Usage = "diagram --file <workflow.yaml> [--type <type>] [--detail summary|full] [--layout grouped|split] [--commands <catalog.yaml>] [--repo-root <abs path>]";

    public static bool Matches(IReadOnlyList<string> args) => args is ["diagram", ..];

    public static string[] Options(string[] args) => Matches(args) ? args[1..] : args;

    public static Task<int> RunAsync(Func<IHost> build, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            using var host = build();
            var config = host.Services.GetRequiredService<IConfiguration>();
            var file = config["file"];
            if (string.IsNullOrWhiteSpace(file))
            {
                stderr.WriteLine($"diagram requires --file <workflow.yaml>. Usage: {Usage}");
                return Task.FromResult(1);
            }

            if (!File.Exists(file))
            {
                stderr.WriteLine($"diagram: '{file}' not found.");
                return Task.FromResult(1);
            }

            var detailText = config["detail"] ?? "summary";
            if (!Enum.TryParse<DiagramDetail>(detailText, ignoreCase: true, out var detail))
            {
                stderr.WriteLine($"diagram: --detail must be summary or full, not '{detailText}'. Usage: {Usage}");
                return Task.FromResult(1);
            }

            var (errors, diagrams) = ValidateHost.Diagrams(host, file, config["type"], detail, grouped: !string.Equals(config["layout"], "split", StringComparison.OrdinalIgnoreCase));
            if (errors.Count > 0)
            {
                foreach (var line in errors)
                {
                    stderr.WriteLine(line);
                }

                stderr.WriteLine($"{errors.Count} problem(s) in {file}.");
                return Task.FromResult(1);
            }

            foreach (var (type, mermaid) in diagrams)
            {
                stdout.WriteLine($"## {type}");
                stdout.WriteLine();
                stdout.WriteLine("```mermaid");
                stdout.Write(mermaid);
                stdout.WriteLine("```");
                stdout.WriteLine();
            }

            return Task.FromResult(0);
        }
        catch (Exception e)
        {
            stderr.WriteLine($"diagram failed: {e.Message}");
            return Task.FromResult(1);
        }
    }
}
