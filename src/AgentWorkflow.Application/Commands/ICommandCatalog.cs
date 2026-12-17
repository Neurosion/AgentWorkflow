namespace AgentWorkflow.Application.Commands;

public interface ICommandCatalog
{
    // Null when the command is unknown or unavailable on this server.
    CommandSpec? Find(string name);

    // Why a declared command can't run here (executable missing, variable unset, ...); empty when available or unknown.
    IReadOnlyList<string> Missing(string name) => [];
}
