using AgentWorkflow.Application.Security;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Cli;

// Asks for the signing key passphrase on the console, no echo. Without a terminal it refuses with `no-console`, which
// PassphraseSources turns into the message that names the headless opt-in setting.
public sealed class ConsolePassphrase(
    Func<bool>? hasConsole = null, Func<ConsoleKeyInfo>? readKey = null, TextWriter? output = null) : IPassphraseSource
{
    private readonly Func<bool> _hasConsole = hasConsole ?? (() => !Console.IsInputRedirected);
    private readonly Func<ConsoleKeyInfo> _readKey = readKey ?? (() => Console.ReadKey(intercept: true));
    private readonly TextWriter _output = output ?? Console.Error;

    public Outcome<char[]> Read(string prompt)
    {
        if (!_hasConsole()) return Outcome<char[]>.Fail(PassphraseSources.NoConsole, "no console for the signing key passphrase");

        _output.Write(prompt);
        var buffer = new List<char>();
        try
        {
            while (true)
            {
                var key = _readKey();
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (buffer.Count > 0) buffer.RemoveAt(buffer.Count - 1);
                    continue;
                }

                if (!char.IsControl(key.KeyChar)) buffer.Add(key.KeyChar);
            }

            _output.WriteLine();
            return buffer.Count == 0
                ? Outcome<char[]>.Fail("passphrase-missing", "The passphrase is empty.")
                : Outcome.Ok(buffer.ToArray());
        }
        finally
        {
            for (var i = 0; i < buffer.Count; i++) buffer[i] = '\0';
        }
    }
}
