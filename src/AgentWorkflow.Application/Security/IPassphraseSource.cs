using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Security;

// Where a signing key passphrase comes from: a console prompt, or (opted in) an environment variable or file. The caller zeroes the array.
public interface IPassphraseSource
{
    Outcome<char[]> Read(string prompt);
}
