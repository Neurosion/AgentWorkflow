using AgentWorkflow.Application.Tools;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Cli.Tool;

// The one place a tool verb's outcome becomes a process exit code: 0 ok, 1 refusal, 2 usage or configuration, 3 store failure.
// A script tells "fix the command" (2), "try again later" (3) and "the workflow said no" (1) apart by the code alone.
internal static class ExitCodes
{
    public const int Ok = 0;
    public const int Refusal = 1;
    public const int Usage = 2;
    public const int Store = 3;

    // The file store raises store-busy when it cannot take an item lock in time; the Cli does not reference the store project.
    public const string StoreBusy = "store-busy";

    // A refusal of the caller's setup, not of the workflow, is recognised by its target, the token argument: the credential is
    // absent, malformed, expired or not ours. The code stays private to ToolCalls (TokenFailureFitnessTests), so it is not named here.
    public const string UsageTarget = ToolArguments.TokenKey;

    public static IReadOnlySet<string> StoreCodes { get; } = new HashSet<string>(StringComparer.Ordinal) { ViolationCode.StoreUnavailable, StoreBusy };

    // internal-error stays a refusal (1): a server fault, not a store fault. A reply carrying several codes takes the highest-numbered
    // class, so a store failure is never reported as a plain refusal.
    public static int For(ToolReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        if (!reply.IsError)
        {
            return Ok;
        }

        var codes = reply.ViolationCodes() ?? [];
        var targets = reply.Targets() ?? [];
        var result = codes.Any(StoreCodes.Contains) ? Store
            : targets.Contains(UsageTarget) ? Usage
            : Refusal;
        return result;
    }

    // Opening the host runs the startup validation: a failure there is a configuration problem (a missing env file, no key). Once
    // the host runs, an I/O or timeout exception is the store's; anything else is a refusal-class failure.
    public static int For(Exception exception, bool starting)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var result = starting ? Usage
            : exception is IOException or TimeoutException or UnauthorizedAccessException ? Store
            : Refusal;
        return result;
    }
}
