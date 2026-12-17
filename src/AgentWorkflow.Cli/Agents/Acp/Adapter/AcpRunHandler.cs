using System.Text;
using System.Text.RegularExpressions;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Agents.Acp.Protocol;

namespace AgentWorkflow.Cli.Agents.Acp.Adapter;

// Receives one run's session updates and permission requests. It never throws: a handler fault would fail the turn.
internal sealed partial class AcpRunHandler : IAcpClientHandler
{
    private readonly IProgress<AgentProgress> _progress;
    private readonly long? _maxTokens;
    private readonly Action<CapKind> _onCap;
    private readonly IReadOnlyList<string> _deniedDirectories;
    private readonly string _workDir;
    private readonly StringBuilder _text = new();
    private readonly Lock _gate = new();
    private long? _tokens;

    public AcpRunHandler(IProgress<AgentProgress> progress, AgentLimits limits, Action<CapKind> onCap, IEnumerable<string> denyRules, string workDir)
    {
        _progress = progress;
        _maxTokens = limits.MaxTokens;
        _onCap = onCap;
        _workDir = workDir;
        _deniedDirectories = [.. denyRules.Select(r => DenyRule().Match(r)).Where(m => m.Success).Select(m => Path.GetFullPath(m.Groups[1].Value)).Distinct()];
    }

    public long? Tokens
    {
        get
        {
            lock (_gate)
            {
                return _tokens;
            }
        }
    }

    public string Text
    {
        get
        {
            lock (_gate)
            {
                return _text.ToString();
            }
        }
    }

    public ValueTask OnSessionUpdateAsync(SessionNotification notification, CancellationToken ct)
    {
        switch (notification.Update)
        {
            case SessionUpdateAgentMessageChunk { Content: ContentBlockText chunk }:
                lock (_gate)
                {
                    _text.AppendLine(chunk.Text);
                }

                break;
            case SessionUpdateUsageUpdate usage:
                // ACP reports the context in use, not a billed total; it is what the agent gives, so it is what is capped.
                var used = (long)Math.Min(usage.Used, long.MaxValue);
                lock (_gate)
                {
                    _tokens = used;
                }

                _progress.Report(new AgentProgress(used, null));
                if (_maxTokens is { } max && used >= max)
                {
                    _onCap(CapKind.MaxTokens);
                }

                break;
        }

        return ValueTask.CompletedTask;
    }

    // Unattended run: allow once, except where the request names a path under a key directory. Only the file
    // locations the agent declares are checked, so this binds host Read/Edit tools, not a shell the agent launches.
    public ValueTask<RequestPermissionResponse> OnRequestPermissionAsync(RequestPermissionRequest request, CancellationToken ct)
    {
        var denied = (request.ToolCall.Locations ?? []).Any(l => IsDenied(l.Path));
        var kinds = denied
            ? new[] { PermissionOptionKind.RejectOnce, PermissionOptionKind.RejectAlways }
            : [PermissionOptionKind.AllowOnce, PermissionOptionKind.AllowAlways];
        var choice = kinds.Select(k => request.Options.FirstOrDefault(o => o.Kind == k)).FirstOrDefault(o => o is not null);
        RequestPermissionOutcome outcome = choice is null
            ? new RequestPermissionOutcomeCancelled()
            : new RequestPermissionOutcomeSelected { OptionId = choice.OptionId };
        return ValueTask.FromResult(new RequestPermissionResponse { Outcome = outcome });
    }

    private bool IsDenied(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path, _workDir);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return _deniedDirectories.Any(d => full.Equals(d, comparison)
            || full.StartsWith(d.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison));
    }

    [GeneratedRegex(@"^(?:Read|Edit)\((.+)/\*\*\)$")]
    private static partial Regex DenyRule();
}
