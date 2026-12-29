using AgentWorkflow.Application.Commands;

namespace AgentWorkflow.Tests.Integration;

internal sealed record RunnerCall(string Name, CommandInvocation Invocation, string State);

// Starts no process: records each invocation with the watched item's stored state at call time, and exits as scripted.
internal sealed class FakeCommandRunner(Func<string> state) : ICommandRunner
{
    private readonly Dictionary<string, int> _exits = [];

    public List<RunnerCall> Calls { get; } = [];

    public IReadOnlyList<string> Names => [.. Calls.Select(c => c.Name)];

    public RunnerCall Call(string name) => Calls.Single(c => c.Name == name);

    public void Exit(string command, int code) => _exits[command] = code;

    public bool Exists(string path) => false;

    public Task<CommandResult> RunAsync(CommandInvocation invocation, CancellationToken ct)
    {
        var name = NameOf(invocation);
        Calls.Add(new(name, invocation, state()));
        return Task.FromResult(new CommandResult(_exits.GetValueOrDefault(name), "", false));
    }

    // The invocation carries no catalog name; the shipped catalog's executable and verb identify it.
    private static string NameOf(CommandInvocation i)
    {
        var args = i.Args.Count > 1 && i.Args[0] == "-C" ? i.Args.Skip(2).ToList() : [.. i.Args];
        return (i.Executable, args.FirstOrDefault(), args.ElementAtOrDefault(1)) switch
        {
            ("gh", _, _) => "open-pr",
            // merge-task, merge-refusal and prepare-task-worktree are named after their scripts.
            ("pwsh", _, _) => Path.GetFileNameWithoutExtension(args.SkipWhile(a => a != "-File").ElementAt(1)),
            ("dotnet", "format", _) => "lint",
            ("dotnet", "test", _) => "run-tests",
            ("git", "worktree", "add") => args.Contains("-b") ? "open-worktree" : "attach-worktree",
            ("git", "worktree", "remove") => "remove-worktree",
            ("git", "branch", "-d") => "delete-branch",
            ("git", "merge", _) => "merge-branch",
            ("git", "push", _) => "push-branch",
            _ => throw new InvalidOperationException($"Unrecognised command: {i.Executable} {string.Join(' ', i.Args)}"),
        };
    }
}
