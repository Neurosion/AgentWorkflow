using System.Text;
using AgentWorkflow.Cli.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentWorkflow.Cli;

// `export-workflow --file <workflow.yaml> [--out <file.json>] [--commands <catalog.yaml>] [--repo-root <abs path>]`: loads the definition as validate-workflow does
// and writes the versioned JSON export (docs/workflow-export.md). Without --out the file lands beside the input with its .yaml/.yml extension replaced by .json.
// An existing target is replaced only on success: the text goes to a unique temp file in the target folder, then moves over the target.
// Lint warnings go to stderr and never fail the export. Needs no vault, token or env. Exit 0 written, 1 invalid, unreadable or unwritable.
public static class ExportWorkflowCommand
{
    public const string Usage = "export-workflow --file <workflow.yaml> [--out <file.json>] [--commands <catalog.yaml>] [--repo-root <abs path>]";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static bool Matches(IReadOnlyList<string> args) => args is ["export-workflow", ..];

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
                stderr.WriteLine($"export-workflow requires --file <workflow.yaml>. Usage: {Usage}");
                return Task.FromResult(1);
            }

            if (!File.Exists(file))
            {
                stderr.WriteLine($"export-workflow: '{file}' not found.");
                return Task.FromResult(1);
            }

            var requested = config["out"];
            if (requested is not null && string.IsNullOrWhiteSpace(requested))
            {
                stderr.WriteLine($"export-workflow: --out must not be blank. Usage: {Usage}");
                return Task.FromResult(1);
            }

            var target = Path.GetFullPath(OutputPath(file, requested));
            if (string.Equals(target, Path.GetFullPath(file), PathComparison))
            {
                stderr.WriteLine($"export-workflow: --out '{target}' is the input file; refusing to overwrite it.");
                return Task.FromResult(1);
            }

            var folder = Path.GetDirectoryName(target)!;
            if (!Directory.Exists(folder))
            {
                stderr.WriteLine($"export-workflow: folder '{folder}' does not exist.");
                return Task.FromResult(1);
            }

            var (errors, warnings, json) = ValidateHost.Export(host, file);
            if (errors.Count > 0)
            {
                foreach (var line in errors)
                {
                    stderr.WriteLine(line);
                }

                stderr.WriteLine($"{errors.Count} problem(s) in {file}.");
                return Task.FromResult(1);
            }

            foreach (var line in warnings)
            {
                stderr.WriteLine(line);
            }

            Write(target, json!);
            stdout.WriteLine($"Wrote {target}");
            return Task.FromResult(0);
        }
        catch (Exception e)
        {
            stderr.WriteLine($"export-workflow failed: {e.Message}");
            return Task.FromResult(1);
        }
    }

    // --out as given; else the input path with a .yaml/.yml extension (any case) replaced by .json, or .json appended.
    internal static string OutputPath(string file, string? output)
    {
        if (!string.IsNullOrWhiteSpace(output))
        {
            return output;
        }

        var extension = Path.GetExtension(file);
        var yaml = extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase) || extension.Equals(".yml", StringComparison.OrdinalIgnoreCase);
        return yaml ? Path.ChangeExtension(file, ".json") : file + ".json";
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static void Write(string target, string json)
    {
        var temp = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, json, Utf8);
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}
