using System.Text.Json;
using AgentWorkflow.Application.Scoping;
using AgentWorkflow.Domain.Primitives;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Mcp.Cli;

// Claude Code PreToolUse contract: exit 0 allows, exit 2 blocks and feeds stderr to the agent.
// Any other code lets the edit through, so every failure path must land on 2.
public sealed class PreToolUseHook(CheckFileScope check, IOptions<HookOptions> options)
{
    public const int Allow = 0;
    public const int Block = 2;

    public async Task<int> RunAsync(TextReader stdin, TextWriter stderr, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(stderr);
        var timeout = options.Value.Timeout;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            // WaitAsync, not the token alone: a reader that ignores cancellation must still not hold the edit open.
            var outcome = await DecideAsync(stdin, cts.Token).WaitAsync(timeout, ct);
            if (outcome is Outcome<FileScopeView>.Ok)
            {
                return Allow;
            }

            foreach (var v in ((Outcome<FileScopeView>.Failed)outcome).Violations)
            {
                await stderr.WriteLineAsync($"File scope blocked the edit: [{v.Code}] {v.Message}");
            }

            return Block;
        }
        catch (Exception e)
        {
            var reason = e is TimeoutException or OperationCanceledException ? $"no answer within {timeout}" : e.Message;
            await stderr.WriteLineAsync($"File scope blocked the edit (fail closed): {reason}");
            return Block;
        }
    }

    private async Task<Outcome<FileScopeView>> DecideAsync(TextReader stdin, CancellationToken ct)
    {
        var input = await stdin.ReadToEndAsync(ct);
        if (Parse(input) is not var (cwd, filePath))
        {
            return Outcome.Fail<FileScopeView>(new Violation(
                ViolationCode.SchemaInvalid, "Hook input is not PreToolUse JSON with 'cwd' and 'tool_input.file_path'.", null));
        }

        return RepoFile.Relativize(cwd, filePath) switch
        {
            Outcome<string>.Ok ok => await check.RunForClaimAsync(ok.Value, ct),
            Outcome<string>.Failed failed => Outcome.Fail<FileScopeView>(failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }

    private static (string Cwd, string FilePath)? Parse(string input)
    {
        using var doc = JsonDocument.Parse(input);
        var root = doc.RootElement;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("cwd", out var cwd) && cwd.ValueKind == JsonValueKind.String
            && root.TryGetProperty("tool_input", out var tool) && tool.ValueKind == JsonValueKind.Object
            && tool.TryGetProperty("file_path", out var file) && file.ValueKind == JsonValueKind.String
            ? (cwd.GetString()!, file.GetString()!)
            : null;
    }
}
