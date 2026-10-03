using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Commands;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Commands;

public sealed class ReloadingCommandCatalogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-catalog-").FullName;
    private readonly string _path;
    private readonly List<string> _reports = [];
    private int _tick;

    public ReloadingCommandCatalogTests() => _path = Path.Combine(_dir, "commands.yaml");

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Yaml(params string[] names) =>
        "commands:\n" + string.Concat(names.Select(n => $"  {n}:\n    executable: git\n"));

    // A distinct timestamp per write, so a quick test never depends on the file system's clock granularity.
    private void Write(string yaml)
    {
        File.WriteAllText(_path, yaml);
        File.SetLastWriteTimeUtc(_path, new DateTime(2030, 1, 1, 0, 0, ++_tick, DateTimeKind.Utc));
    }

    private ReloadingCommandCatalog Started(string yaml)
    {
        Write(yaml);
        return ((Outcome<ReloadingCommandCatalog>.Ok)ReloadingCommandCatalog.Load(_path, new(_ => "x", _ => true, true), _reports.Add)).Value;
    }

    [Fact]
    public void A_valid_edit_applies_without_a_restart()
    {
        var catalog = Started(Yaml("lint"));
        catalog.Find("push").ShouldBeNull();

        Write(Yaml("lint", "push"));

        catalog.Find("push").ShouldNotBeNull();
        catalog.Failure.ShouldBeNull();
    }

    [Fact]
    public void A_removed_command_stops_being_offered()
    {
        var catalog = Started(Yaml("lint", "push"));

        Write(Yaml("lint"));

        catalog.Find("push").ShouldBeNull();
    }

    [Fact]
    public void An_invalid_edit_keeps_the_last_good_catalog_and_reports_why()
    {
        var catalog = Started(Yaml("lint"));

        Write("commands:\n  lint: [not, a, command]\n");

        catalog.Find("lint").ShouldNotBeNull();
        catalog.Failure.ShouldNotBeNull().ShouldContain("keeping the last good one");
        _reports.ShouldHaveSingleItem();
    }

    [Fact]
    public void A_bad_edit_is_reported_once_and_a_later_fix_applies_and_clears_it()
    {
        var catalog = Started(Yaml("lint"));
        Write("commands: nope\n");
        catalog.Find("lint");
        catalog.Find("lint");
        _reports.Count.ShouldBe(1);

        Write(Yaml("lint", "push"));

        catalog.Find("push").ShouldNotBeNull();
        catalog.Failure.ShouldBeNull();
    }

    [Fact]
    public void A_deleted_file_keeps_the_last_good_catalog()
    {
        var catalog = Started(Yaml("lint"));

        File.Delete(_path);

        catalog.Find("lint").ShouldNotBeNull();
        catalog.Failure.ShouldNotBeNull();
    }

    [Fact]
    public void A_broken_file_at_startup_is_refused()
    {
        Write("commands: nope\n");

        ReloadingCommandCatalog.Load(_path, new(_ => "x", _ => true, true)).ShouldBeOfType<Outcome<ReloadingCommandCatalog>.Failed>();
    }
}
