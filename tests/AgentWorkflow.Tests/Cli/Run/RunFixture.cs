using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Security;
using AgentWorkflow.Tests.Workflows;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Run;

// A real file store, a real workflow file and real signing keys in a temp folder; agents are pwsh stubs (never `claude`).
internal sealed class RunFixture : IDisposable
{
    public const string TwoRoleWorkflow = """
        roles: [dev, qa, human]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  claim: {roles: dev, lease: PT1H}
                  finish: {roles: dev, to: review, if: {lease-claimed-by: true}, do: [lease-release]}
              review:
                actions:
                  claim: {roles: qa, lease: PT1H}
                  pass: {roles: qa, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    // story and bug, both claimable by dev: the run filters tell them apart.
    public const string StoryAndBugWorkflow = """
        roles: [dev, human]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  claim: {roles: dev, lease: PT1H}
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
          bug:
            initial: open
            states:
              open:
                actions:
                  claim: {roles: dev, lease: PT1H}
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("aw-run-");

    public RunFixture(string? workflowYaml = null)
    {
        Directory.CreateDirectory(Store);
        Workflow = workflowYaml is null
            ? Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples", "features", "01-minimal.workflow.yaml")
            : Write("workflow.yaml", workflowYaml);
    }

    public string Root => _dir.FullName;

    public string Store => Path.Combine(Root, "store");

    public string Workflow { get; }

    public string Log => Path.Combine(Root, "run", "runs.jsonl");

    public string StopFile => Path.Combine(Root, "stop.flag");

    public string Write(string name, string text)
    {
        var path = Path.Combine(Root, name);
        File.WriteAllText(path, text);
        return path;
    }

    public string NotePath(string id) => Path.Combine(Store, id + ".json");

    public void Item(string id, string status = "open", string? leaseOwner = null, string type = "story", long? priority = null)
    {
        var fields = new Dictionary<string, object?> { ["type"] = type, ["title"] = id };
        if (priority is { } p)
        {
            fields["priority"] = p;
        }

        if (leaseOwner is not null)
        {
            fields[LeaseFields.ClaimedBy] = leaseOwner;
            fields[LeaseFields.Expires] = "2099-01-01T00:00:00.0000000Z";
        }

        new FileStateStore(Store).Seed(new ItemSnapshot(id, status, fields, 0)).GetAwaiter().GetResult().IsOk.ShouldBeTrue();
    }

    // A stub agent: records its working directory and the prompt it was given on stdin, then exits 0.
    public (string Command, string[] Args, string Marker) Stub(string name)
    {
        var marker = Path.Combine(Root, name + ".out");
        var script = Write(name + ".ps1", $"$in = [Console]::In.ReadToEnd()\nSet-Content -LiteralPath '{marker}' -Value (\"cwd=\" + (Get-Location).Path + \"`n\" + $in)\n");
        return ("pwsh", ["-NoProfile", "-File", script], marker);
    }

    public string[] Args(IReadOnlyDictionary<string, string>? agents = null, IReadOnlyDictionary<string, string>? roles = null, params string[] extra)
    {
        var args = new List<string>
        {
            "--Store:Kind", "file", "--Store:File:Root", Store, "--Workflows:default:Path", Workflow,
            "--Session:PublicKeyPath", TestKeys.Primary.PublicKeyPath, "--Session:PrivateKeyPath", TestKeys.Primary.EncryptedPrivateKeyPath,
            "--CallLog:Enabled", "false", "--Run:Log:Path", Log, "--Run:Stop:File", StopFile, "--Worktree:RepoRoot", Root,
        };
        args.AddRange(TestKeys.PassphraseArgs.SelectMany(a => a.Split((char)61, 2)));
        foreach (var (name, spec) in agents ?? new Dictionary<string, string>())
        {
            var parts = spec.Split('|');
            args.AddRange(["--Run:Agents:" + name + ":Kind", "cli", "--Run:Agents:" + name + ":Command", parts[0]]);
            for (var i = 1; i < parts.Length; i++)
            {
                args.AddRange(["--Run:Agents:" + name + ":Args:" + (i - 1), parts[i]]);
            }
        }

        foreach (var (role, agent) in roles ?? new Dictionary<string, string>())
        {
            args.AddRange(["--Run:Roles:" + role + ":Agent", agent]);
        }

        args.AddRange(extra);
        return [.. args];
    }

    public static string Spec(string command, string[] args) => string.Join('|', [command, .. args]);

    public IHost Host(TextWriter report, string[] args) => RunHost.CreateBuilder(args, report).Build();

    public void Dispose()
    {
        try
        {
            _dir.Delete(true);
        }
        catch (IOException)
        {
            // a stub may still hold a handle for a moment; the temp folder is disposable
        }
    }
}
