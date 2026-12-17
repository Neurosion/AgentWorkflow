using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Security;

// The passphrase from the first line of an owner-only file. A file other accounts can read, or a symlink, is refused.
public sealed class FilePassphrase(string path) : IPassphraseSource
{
    public Outcome<char[]> Read(string prompt)
    {
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        if (!info.Exists) return Outcome<char[]>.Fail("passphrase-missing", $"Passphrase file {full} does not exist.");
        if (info.LinkTarget is not null) return Outcome<char[]>.Fail("passphrase-file-unsafe", $"Passphrase file {full} is a link; point the setting at the file itself.");
        if (!SigningKeyFiles.IsOwnerOnly(full)) return Outcome<char[]>.Fail("passphrase-file-unsafe", $"Passphrase file {full} is readable by other accounts. Restrict it to your account.");

        string first;
        try
        {
            using var reader = new StreamReader(full);
            first = reader.ReadLine() ?? "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Outcome<char[]>.Fail("passphrase-missing", $"Passphrase file {full} cannot be read: {e.Message}");
        }

        return first.Length == 0
            ? Outcome<char[]>.Fail("passphrase-missing", $"Passphrase file {full} has an empty first line.")
            : Outcome.Ok(first.ToCharArray());
    }
}
