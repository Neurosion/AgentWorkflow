using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Infrastructure.Commands;

// Serves the catalog file and picks up edits without a restart. A file that fails validation (or vanishes)
// leaves the last good catalog in force and is reported through Failure, so a bad edit never opens or closes the allowlist half-way.
public sealed class ReloadingCommandCatalog : ICommandCatalog
{
    private readonly string _path;
    private readonly CommandHost _host;
    private readonly Action<string>? _report;
    private readonly Lock _gate = new();
    private YamlCommandCatalog _current;
    private (DateTime Written, long Length) _seen;

    private ReloadingCommandCatalog(string path, CommandHost host, YamlCommandCatalog first, Action<string>? report)
    {
        _path = Path.GetFullPath(path);
        _host = host;
        _current = first;
        _report = report;
        _seen = Stamp();
    }

    // Why the newest edit was refused; null while the file in force is the file on disk.
    public string? Failure { get; private set; }

    // The first load is strict: a broken file at startup stops the server.
    public static Outcome<ReloadingCommandCatalog> Load(string path, CommandHost host, Action<string>? report = null) =>
        YamlCommandCatalog.Load(path, host) switch
        {
            Outcome<YamlCommandCatalog>.Ok ok => Outcome.Ok(new ReloadingCommandCatalog(path, host, ok.Value, report)),
            Outcome<YamlCommandCatalog>.Failed failed => Outcome.Fail<ReloadingCommandCatalog>(failed.Violations),
            _ => throw new InvalidOperationException("Unreachable."),
        };

    public CommandSpec? Find(string name) => Current().Find(name);

    public IReadOnlyList<string> Missing(string name) => Current().Missing(name);

    private YamlCommandCatalog Current()
    {
        lock (_gate)
        {
            var now = Stamp();
            if (now == _seen)
            {
                return _current;
            }

            _seen = now;
            Refresh();
            return _current;
        }
    }

    private void Refresh()
    {
        string message;
        try
        {
            switch (YamlCommandCatalog.Load(_path, _host))
            {
                case Outcome<YamlCommandCatalog>.Ok ok:
                    _current = ok.Value;
                    Failure = null;
                    return;
                case Outcome<YamlCommandCatalog>.Failed failed:
                    message = string.Join("; ", failed.Violations.Select(v => v.Message));
                    break;
                default:
                    throw new InvalidOperationException("Unreachable.");
            }
        }
        catch (IOException e)
        {
            message = e.Message;
        }
        catch (UnauthorizedAccessException e)
        {
            message = e.Message;
        }

        Failure = $"Command catalog '{_path}' not reloaded, keeping the last good one: {message}";
        _report?.Invoke(Failure);
    }

    // A missing file stamps as a distinct value, so its deletion and its return both count as changes.
    private (DateTime, long) Stamp() =>
        File.Exists(_path) ? (File.GetLastWriteTimeUtc(_path), new FileInfo(_path).Length) : (DateTime.MinValue, -1);
}
